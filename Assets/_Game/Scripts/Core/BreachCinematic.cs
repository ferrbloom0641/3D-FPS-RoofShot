using UnityEngine;
using UnityEngine.AI;
using UnityEngine.InputSystem;

namespace RooftopContract
{
    /// <summary>
    /// The cut between the sniping and the defense. It used to be a single frame: the camera
    /// jumped from the scope to the cover wall facing the other way, and three attackers were
    /// already standing in the doorway. Now it is told in shots:
    ///
    ///   1. The scope fades to black.
    ///   2. A stairwell, seen from the top landing: the assault column running up the flights.
    ///   3. The roof door, from between the cooling towers: kicked open, and the first wave
    ///      pours out at the camera. These are the real attackers, so the cut back to the
    ///      player picks the fight up exactly where the shot left it.
    ///   4. The camera eases from there to the player's cover and hands control back.
    ///
    /// Holding the left mouse button skips to the end. The survival clock and the attackers'
    /// fire are both held for the whole sequence, so watching it costs the player nothing.
    /// </summary>
    public class BreachCinematic : MonoBehaviour
    {
        public static BreachCinematic Instance { get; private set; }

        [Header("Refs")]
        public PlayerRoot player;
        public AssaultDirector assault;
        public Transform stairCamera;
        public Transform[] stairPath;
        public Transform doorCamera;
        public Transform doorHinge;

        [Header("Timing (s)")]
        public float fadeOutTime = 0.5f;
        public float stairShotTime = 3.5f;
        public float doorShotTime = 2.5f;
        [Tooltip("문 컷이 시작되고 문이 박살나기까지")]
        public float doorKickAt = 0.4f;
        public float blendTime = 1.0f;

        [Header("Stairwell column")]
        public int runnerCount = 8;
        [Tooltip("앞사람과의 간격 (m). 사람마다 이 범위에서 무작위로 정한다 — 같으면 줄 맞춰 행진하는 것처럼 보인다.")]
        public Vector2 runnerSpacing = new Vector2(0.8f, 1.8f);
        [Tooltip("계단을 오르는 속도 (m/s). 선두는 컷이 끝날 때 마지막 계단을 다 오르도록 역산해 배치되므로, " +
                 "느릴수록 출발 지점이 위쪽 출구에 가까워진다.")]
        public float runnerSpeed = 2.2f;
        [Tooltip("러너 애니메이터의 Speed 값. 돌격대 컨트롤러는 1.4 가 걷기, 4.2 가 달리기다.")]
        public float runnerAnimSpeed = 2.2f;
        [Range(0f, 1f)] public float runnerSmgChance = 0.6f;
        [Tooltip("상체를 들어 위층을 겨누며 오르는 인원 수. 소총을 든 인원 중에서, 선두부터 고른다.")]
        public int runnerCheckCount = 3;
        [Tooltip("선두가 겨누는 지점: 경로상 이만큼 앞 (m).")]
        public float leadCheckAhead = 2.5f;

        [Header("Cameras")]
        public float stairFov = 60f;
        public float doorFov = 62f;
        public float doorPushIn = 0.5f;
        public float kickShake = 0.06f;

        [Header("Door")]
        public float doorOpenAngle = -100f;
        public float doorSwingTime = 0.16f;

        [Header("Skip")]
        [Tooltip("마우스 왼쪽을 이만큼 누르고 있으면 건너뛴다")]
        public float skipHoldTime = 1.0f;

        [TextArea] public string stairCue = "계단실에서 발소리. 돌격대가 올라온다.";

        public bool Playing { get; private set; }
        /// <summary>0..1, how far the letterbox bars are in.</summary>
        public float Letterbox { get; private set; }
        /// <summary>0..1, black over the whole frame.</summary>
        public float Blackout { get; private set; }
        /// <summary>0..1, how far through the skip hold the player is.</summary>
        public float SkipProgress { get; private set; }
        /// <summary>The scope picture is still up (during the first fade).</summary>
        public bool ShowScope { get; private set; }
        /// <summary>The skip prompt is worth showing.</summary>
        public bool ShowSkipHint => Playing && clock > fadeOutTime;

        enum Shot { None, Fade, Stairs, Door, Blend }

        Shot shot;
        float clock;
        bool started;
        bool kicked;
        float kickClock = -1f;
        bool skipArmed;
        float skipHeld;

        Camera cam;
        GameObject[] runners;
        Animator[] runnerAnimators;
        StairCheckPose[] runnerChecks;
        Vector3[] runnerWellOffset;
        Vector3[] path;
        float[] pathDistance;
        float pathLength;
        Vector3 blendFromPosition;
        Quaternion blendFromRotation;
        float blendFromFov;
        Quaternion doorClosed;

        void Awake()
        {
            // Only a scene that was generated with the set takes the phase change over.
            if (stairCamera != null && doorCamera != null && doorHinge != null) Instance = this;
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            var director = MissionDirector.Instance;
            if (director != null) director.PhaseChanged -= OnPhaseChanged;
        }

        void Start()
        {
            if (Instance != this) return;
            if (player == null) player = FindFirstObjectByType<PlayerRoot>();
            if (assault == null) assault = GetComponent<AssaultDirector>();
            cam = player != null ? player.playerCamera : null;
            doorClosed = doorHinge.localRotation;
            CachePath();

            var director = MissionDirector.Instance;
            if (director != null) director.PhaseChanged += OnPhaseChanged;
        }

        void OnPhaseChanged(MissionPhase phase)
        {
            if (phase != MissionPhase.Defense || started) return;
            if (player == null || cam == null || assault == null)
            {
                // Nothing to film with; fall back to the old hard cut.
                Instance = null;
                if (player != null) player.EnterDefenseMode();
                if (assault != null) { assault.BeginBreach(); assault.ReleaseAssault(); }
                return;
            }

            started = true;
            Playing = true;
            clock = 0f;
            shot = Shot.Fade;
            ShowScope = true;
            // The last shot was usually fired with this button; it only counts toward a skip
            // once it has been let go.
            skipArmed = Mouse.current == null || !Mouse.current.leftButton.isPressed;

            MissionDirector.Instance.HoldDefenseClock = true;
            assault.HoldFire = true;
            player.BeginCinematic();
        }

        void Update()
        {
            TickDoor();
            if (!Playing || Time.timeScale <= 0.01f) return;

            clock += Time.deltaTime;
            if (TickSkip()) { Finish(); return; }

            float stairsAt = fadeOutTime;
            float doorAt = stairsAt + stairShotTime;
            float blendAt = doorAt + doorShotTime;
            float endAt = blendAt + blendTime;

            if (clock < stairsAt)
            {
                float k = clock / Mathf.Max(0.01f, fadeOutTime);
                Blackout = k;
                Letterbox = k;
            }
            else if (clock < doorAt)
            {
                if (shot != Shot.Stairs) EnterStairs();
                float s = clock - stairsAt;
                Blackout = 1f - Mathf.Clamp01(s / 0.3f);
                Letterbox = 1f;
                TickRunners(s);
                // A slow drift so the frame is alive: a little lower and a little round.
                float u = s / stairShotTime;
                cam.transform.SetPositionAndRotation(
                    stairCamera.position + Vector3.down * (0.25f * u),
                    Quaternion.Euler(0f, -3f * u, 0f) * stairCamera.rotation);
            }
            else if (clock < blendAt)
            {
                if (shot != Shot.Door) EnterDoor();
                float s = clock - doorAt;
                Blackout = 0f;
                if (!kicked && s >= doorKickAt) Kick();

                Vector3 pos = doorCamera.position + doorCamera.forward * (doorPushIn * Mathf.SmoothStep(0f, 1f, s / doorShotTime));
                if (kickClock >= 0f && kickClock < 0.35f)
                {
                    float fade = 1f - kickClock / 0.35f;
                    pos += Random.insideUnitSphere * (kickShake * fade);
                }
                cam.transform.SetPositionAndRotation(pos, doorCamera.rotation);
            }
            else if (clock < endAt)
            {
                if (shot != Shot.Blend) EnterBlend();
                float k = Mathf.SmoothStep(0f, 1f, (clock - blendAt) / Mathf.Max(0.01f, blendTime));
                cam.transform.SetPositionAndRotation(
                    Vector3.Lerp(blendFromPosition, player.DefenseStartPosition, k),
                    Quaternion.Slerp(blendFromRotation, player.DefenseStartRotation, k));
                cam.fieldOfView = Mathf.Lerp(blendFromFov, PlayerRoot.DefenseFov, k);
                Letterbox = 1f - k;
            }
            else
            {
                Finish();
            }
        }

        // ------------------------------------------------------------------ shots

        void EnterStairs()
        {
            shot = Shot.Stairs;
            ShowScope = false;
            cam.fieldOfView = stairFov;
            cam.transform.SetPositionAndRotation(stairCamera.position, stairCamera.rotation);
            SpawnRunners();
            if (SubtitleFeed.Instance != null && !string.IsNullOrEmpty(stairCue))
                SubtitleFeed.Instance.Show(stairCue, stairShotTime);
        }

        void EnterDoor()
        {
            shot = Shot.Door;
            ClearRunners();
            cam.fieldOfView = doorFov;
            cam.transform.SetPositionAndRotation(doorCamera.position, doorCamera.rotation);
        }

        void EnterBlend()
        {
            shot = Shot.Blend;
            blendFromPosition = doorCamera.position + doorCamera.forward * doorPushIn;
            blendFromRotation = doorCamera.rotation;
            blendFromFov = cam.fieldOfView;
        }

        void Kick()
        {
            kicked = true;
            kickClock = 0f;
            GameAudio.PlayDoorSlam(doorHinge.position + Vector3.up * 1.1f);
            assault.BeginBreach();
        }

        void Finish()
        {
            if (!Playing) return;
            Playing = false;
            shot = Shot.None;
            ShowScope = false;
            Letterbox = 0f;
            Blackout = 0f;
            SkipProgress = 0f;
            ClearRunners();

            // A skip can land before the door shot; the door still has to go in.
            if (!kicked)
            {
                kicked = true;
                kickClock = doorSwingTime + 10f;   // already swung
                doorHinge.localRotation = doorClosed * Quaternion.Euler(0f, doorOpenAngle, 0f);
                assault.BeginBreach();
            }

            if (MissionDirector.Instance != null) MissionDirector.Instance.HoldDefenseClock = false;
            player.EnterDefenseMode();
            assault.ReleaseAssault();
        }

        bool TickSkip()
        {
            var mouse = Mouse.current;
            if (mouse == null) return false;
            bool held = mouse.leftButton.isPressed;
            if (!skipArmed)
            {
                if (!held) skipArmed = true;
                return false;
            }

            skipHeld = held ? skipHeld + Time.deltaTime : 0f;
            SkipProgress = Mathf.Clamp01(skipHeld / Mathf.Max(0.01f, skipHoldTime));
            return SkipProgress >= 1f;
        }

        // ------------------------------------------------------------------ door

        void TickDoor()
        {
            if (kickClock < 0f || doorHinge == null) return;
            kickClock += Time.deltaTime;

            float angle;
            if (kickClock < doorSwingTime)
            {
                float x = kickClock / doorSwingTime;
                angle = doorOpenAngle * (1f - (1f - x) * (1f - x) * (1f - x));
            }
            else
            {
                // Hits its stop and shudders back a little.
                float u = kickClock - doorSwingTime;
                if (u > 1.5f) return;
                angle = doorOpenAngle * (1f - 0.09f * Mathf.Exp(-6f * u) * Mathf.Abs(Mathf.Sin(14f * u)));
            }
            doorHinge.localRotation = doorClosed * Quaternion.Euler(0f, angle, 0f);
        }

        // ------------------------------------------------------------------ the column

        void CachePath()
        {
            int n = stairPath != null ? stairPath.Length : 0;
            path = new Vector3[n];
            pathDistance = new float[n];
            pathLength = 0f;
            for (int i = 0; i < n; i++)
            {
                path[i] = stairPath[i] != null ? stairPath[i].position : (i > 0 ? path[i - 1] : Vector3.zero);
                if (i > 0) pathLength += Vector3.Distance(path[i - 1], path[i]);
                pathDistance[i] = pathLength;
            }
        }

        Vector3 PathPoint(float distance, out Vector3 tangent)
        {
            tangent = Vector3.forward;
            if (path.Length == 0) return Vector3.zero;
            if (path.Length == 1) return path[0];
            distance = Mathf.Clamp(distance, 0f, pathLength);
            for (int i = 1; i < path.Length; i++)
            {
                if (distance > pathDistance[i] && i < path.Length - 1) continue;
                float span = pathDistance[i] - pathDistance[i - 1];
                float k = span > 0.0001f ? (distance - pathDistance[i - 1]) / span : 1f;
                tangent = path[i] - path[i - 1];
                return Vector3.Lerp(path[i - 1], path[i], Mathf.Clamp01(k));
            }
            return path[path.Length - 1];
        }

        /// <summary>Where the lead man is at the start of the shot: he tops the last flight as it cuts.</summary>
        float HeadStart => Mathf.Max(ColumnLength, pathLength - runnerSpeed * stairShotTime);

        /// <summary>How far each man runs behind the lead, rolled once per cutscene.</summary>
        float[] runnerOffsets;
        float ColumnLength => runnerOffsets != null && runnerOffsets.Length > 0 ? runnerOffsets[runnerOffsets.Length - 1] : 0f;

        void RollSpacing()
        {
            runnerOffsets = new float[runnerCount];
            for (int i = 1; i < runnerCount; i++)
                runnerOffsets[i] = runnerOffsets[i - 1] + Random.Range(runnerSpacing.x, runnerSpacing.y);
        }

        void SpawnRunners()
        {
            var templates = assault.guardPrefabs;
            if (templates == null || templates.Length == 0 || path.Length < 2) return;

            RollSpacing();
            runners = new GameObject[runnerCount];
            runnerAnimators = new Animator[runnerCount];
            runnerChecks = new StairCheckPose[runnerCount];
            runnerWellOffset = new Vector3[runnerCount];
            int checkersPicked = 0;
            for (int i = 0; i < runnerCount; i++)
            {
                var template = templates[Random.Range(0, templates.Length)];
                if (template == null) continue;

                Vector3 pos = PathPoint(HeadStart - runnerOffsets[i], out Vector3 tangent);
                tangent.y = 0f;
                Quaternion rot = tangent.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(tangent) : Quaternion.identity;

                // The templates are parked disabled, so the clone is born disabled too. Strip the
                // fighting parts before it ever wakes: this one only runs.
                var go = Instantiate(template, pos, rot);
                go.name = "BreachRunner";
                var ai = go.GetComponent<AssaultGuard>();
                if (ai != null) DestroyImmediate(ai);
                var agent = go.GetComponent<NavMeshAgent>();
                if (agent != null) DestroyImmediate(agent);
                go.SetActive(true);

                bool smg = Random.value < runnerSmgChance;
                assault.ArmActor(go, smg);
                runners[i] = go;
                var animator = go.GetComponentInChildren<Animator>();
                runnerAnimators[i] = animator;

                // Same stance rule as the real attackers: a pistol carrier runs the pistol graph,
                // a rifle carrier the rifle locomotion.
                if (animator != null)
                {
                    foreach (var p in animator.parameters)
                        if (p.name == "IsPistol") { animator.SetBool("IsPistol", !smg); break; }

                    // Rifle carriers climb with the weapon shouldered: the upper-body layer holds
                    // the aim frame while the base layer walks the legs.
                    int aimLayer = animator.GetLayerIndex("UpperAim");
                    if (smg && aimLayer >= 0) animator.SetLayerWeight(aimLayer, 1f);
                }

                // A few rifle carriers climb covering the stairs above instead of just running.
                // Picked from the front: the lead man is the one who has to clear what is ahead.
                if (smg && checkersPicked < runnerCheckCount)
                {
                    checkersPicked++;
                    runnerChecks[i] = go.AddComponent<StairCheckPose>();
                    // Each one covers a different patch of the well above, so the muzzles fan out.
                    runnerWellOffset[i] = new Vector3(Random.Range(-0.5f, 0.5f), Random.Range(2.4f, 4.0f), Random.Range(-0.6f, 0.6f));
                }
            }
            TickRunners(0f);
        }

        void TickRunners(float s)
        {
            if (runners == null) return;
            float head = HeadStart + runnerSpeed * s;
            for (int i = 0; i < runners.Length; i++)
            {
                var go = runners[i];
                if (go == null) continue;
                Vector3 pos = PathPoint(head - runnerOffsets[i], out Vector3 tangent);
                tangent.y = 0f;
                go.transform.position = pos;
                if (tangent.sqrMagnitude > 0.0001f)
                    go.transform.rotation = Quaternion.Slerp(go.transform.rotation,
                        Quaternion.LookRotation(tangent), 1f - Mathf.Exp(-14f * Time.deltaTime));
                if (runnerAnimators[i] != null) runnerAnimators[i].SetFloat("Speed", runnerAnimSpeed);

                var check = runnerChecks[i];
                if (check == null) continue;
                if (i == 0)
                {
                    // The lead covers the landing / flight he is about to step onto, at chest height.
                    check.target = PathPoint(head + leadCheckAhead, out _) + Vector3.up * 1.5f;
                }
                else
                {
                    // The rest cover the open well above them: the gap between the flights is where
                    // someone on a higher landing would shoot down from. The stair camera hangs over
                    // that well, so its plan position is the well's centre line.
                    Vector3 o = runnerWellOffset[i];
                    check.target = new Vector3(stairCamera.position.x + o.x, pos.y + o.y, stairCamera.position.z + o.z);
                }
            }
        }

        void ClearRunners()
        {
            if (runners == null) return;
            foreach (var go in runners)
                if (go != null) Destroy(go);
            runners = null;
            runnerAnimators = null;
            runnerChecks = null;
            runnerWellOffset = null;
        }
    }
}
