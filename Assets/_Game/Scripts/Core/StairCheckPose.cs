using UnityEngine;

namespace RooftopContract
{
    /// <summary>
    /// Turns a climbing actor's upper body onto a point above them, legs left to the clip.
    ///
    /// A team going up a stairwell does not run with its eyes on its feet: the muzzles cover the
    /// landing ahead and the open well above, where a defender would lean over the rail. There is
    /// no clip for that, so the walk/run clip drives the legs and this bends the spine on top of it.
    ///
    /// The bend is spread over Spine / Chest / UpperChest as one world rotation split into parts,
    /// so both arms and the weapon in the right hand ride along with the chest and the support hand
    /// stays on the fore-end. It is applied after the Animator has written the pose (LateUpdate)
    /// and taken back off at the start of the next frame (Update), so the support-hand IK, which
    /// reads the weapon's transform during the animation pass, always solves against the pose the
    /// clip made rather than one already bent by this.
    /// </summary>
    public class StairCheckPose : MonoBehaviour
    {
        [Tooltip("겨누는 지점 (월드)")]
        public Vector3 target;
        [Tooltip("위로 드는 최대 각도")]
        public float maxPitch = 55f;
        [Tooltip("옆으로 트는 최대 각도")]
        public float maxYaw = 60f;
        [Tooltip("클립의 대기 자세가 총구를 살짝 내리고 있는 만큼 더 든다")]
        public float pitchBias = 8f;
        [Tooltip("자세가 들어오는 시간 (초)")]
        public float easeIn = 0.35f;
        [Tooltip("겨누는 방향이 따라가는 속도. 클수록 빠르다.")]
        public float follow = 8f;

        static readonly HumanBodyBones[] Chain = { HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest };
        static readonly float[] ChainShare = { 0.25f, 0.35f, 0.4f };

        Transform[] bones;
        float[] shares;
        Quaternion[] clipPose;
        Transform top;
        bool applied;
        float weight;
        float yaw, pitch;
        bool aimed;

        void Awake()
        {
            var animator = GetComponentInChildren<Animator>();
            if (animator == null || !animator.isHuman) { enabled = false; return; }

            int n = 0;
            var found = new Transform[Chain.Length];
            var share = new float[Chain.Length];
            float total = 0f;
            for (int i = 0; i < Chain.Length; i++)
            {
                var b = animator.GetBoneTransform(Chain[i]);
                if (b == null) continue;   // UpperChest is optional in a humanoid avatar
                found[n] = b;
                share[n] = ChainShare[i];
                total += ChainShare[i];
                n++;
            }
            if (n == 0) { enabled = false; return; }

            bones = new Transform[n];
            shares = new float[n];
            clipPose = new Quaternion[n];
            for (int i = 0; i < n; i++)
            {
                bones[i] = found[i];
                shares[i] = share[i] / total;   // the parts always add up to the whole bend
            }
            top = bones[n - 1];
        }

        void Update()
        {
            if (!applied) return;
            for (int i = 0; i < bones.Length; i++) bones[i].localRotation = clipPose[i];
            applied = false;
        }

        void LateUpdate()
        {
            if (bones == null) return;

            // Measured in the actor's own frame: yaw off the facing, pitch above the horizontal.
            Vector3 local = transform.InverseTransformDirection(target - top.position);
            float flat = new Vector2(local.x, local.z).magnitude;
            if (flat < 0.0001f && Mathf.Abs(local.y) < 0.0001f) return;
            float wantYaw = Mathf.Clamp(Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg, -maxYaw, maxYaw);
            float wantPitch = Mathf.Clamp(Mathf.Atan2(local.y, flat) * Mathf.Rad2Deg + pitchBias, -10f, maxPitch);

            if (!aimed) { yaw = wantYaw; pitch = wantPitch; aimed = true; }
            float k = 1f - Mathf.Exp(-follow * Time.deltaTime);
            yaw = Mathf.Lerp(yaw, wantYaw, k);
            pitch = Mathf.Lerp(pitch, wantPitch, k);
            weight = easeIn > 0.001f ? Mathf.MoveTowards(weight, 1f, Time.deltaTime / easeIn) : 1f;
            float w = Mathf.SmoothStep(0f, 1f, weight);

            // Raise first (about the actor's right), then turn (about up): forward ends up on the target.
            Quaternion bend = Quaternion.AngleAxis(yaw * w, transform.up)
                            * Quaternion.AngleAxis(-pitch * w, transform.right);

            for (int i = 0; i < bones.Length; i++) clipPose[i] = bones[i].localRotation;
            // Parent first: every part is a power of the same rotation, so the parts compose back
            // into the whole bend no matter which pivot each one turns about.
            for (int i = 0; i < bones.Length; i++)
                bones[i].rotation = Quaternion.Slerp(Quaternion.identity, bend, shares[i]) * bones[i].rotation;
            applied = true;
        }
    }
}
