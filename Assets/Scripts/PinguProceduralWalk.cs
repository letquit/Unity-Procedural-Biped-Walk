using UnityEngine;
using UnityEngine.Animations.Rigging;   // TwoBoneIKConstraint / RigBuilder
using UnityEngine.Playables;            // PlayableGraph / DirectorUpdateMode

/// <summary>
/// 静态 Pingu Rig 的平地世界空间落脚系统。
/// 数据流：
///   PinguMovement 移动 motionRoot → 本脚本读速度/转向 →
///   预测每只脚该落哪 → 驱动 TwoBoneIKConstraint.target → IK 求解腿骨。
///
/// 三态模型（每只脚）：
///   home     = 如果脚粘在 motionRoot 上（含 bodySink），现在会在哪
///   planted  = 上次决定并已落定的世界位置（世界锁定）
///   target   = IK 当前求解目标（落地时 = planted；摆动时 = Lerp + 弧线）
///
/// 继承关系：必须挂在有 Animator + RigBuilder 的物体上。
/// DefaultExecutionOrder(10000)：最后执行，确保 motionRoot 已被 PinguMovement 更新。
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(Animator), typeof(RigBuilder))]
[DefaultExecutionOrder(10000)]
public sealed class PinguProceduralWalk : MonoBehaviour
{
    [Header("Rig")]
    [SerializeField] private Transform motionRoot;    // 身体根（通常 = transform）
    [SerializeField] private Transform metarig;       // 骨架根（会随 bodySink 下沉）
    [SerializeField] private TwoBoneIKConstraint leftLeg;   // 左腿 IK 约束
    [SerializeField] private TwoBoneIKConstraint rightLeg;  // 右腿 IK 约束

    [Header("Gait (metres at scale 1, seconds, degrees)")]
    [SerializeField, Min(0)]       private float bodySink = 0.078f;            // 骨盆下沉量（让腿弯曲）
    [SerializeField, Min(0.001f)]  private float stepThreshold = 0.055f;       // 迈步水平阈值
    [SerializeField, Min(0.01f)]   private float stepDuration = 0.1f;          // 迈步时长（秒）
    [SerializeField, Min(0)]       private float stepHeight = 0.035f;          // 抬脚高度
    [SerializeField, Range(1,180)] private float turnThreshold = 20f;          // 转向阈值（度）
    [SerializeField, Min(0)]       private float predictionTime = 0.132f;      // 速度预测时间
    [SerializeField, Min(0)]       private float maxPredictionDistance = 0.16f; // 预测距离上限
    [SerializeField, Min(0.001f)]  private float velocitySmoothTime = 0.035f;  // 速度平滑时间

    // ======================================================================
    // 单脚状态机
    // ======================================================================
    private sealed class Foot
    {
        public Transform hip, knee, ankle, target;  // 髋 / 膝 / 踝 / IK 目标
        public Pose restLocal;    // 锚点局部空间的静止踝位置（含脚底间隙）
        public Pose home;         // 当前帧"如果脚粘在身体上"的位置（随 motionRoot 移动）
        public Pose planted;      // 上次落定的世界位置（锁定）
        public Pose start, end;   // 本次摆动的起止
        public float elapsed;     // 摆动已持续时间
        public float length;      // 腿总长（上下段之和）
        public float safeRadius;  // 当前高度下能伸到的水平最大半径
        public bool swinging;     // 是否在摆动

        public Foot(TwoBoneIKConstraintData leg, Transform reference)
        {
            hip = leg.root;
            knee = leg.mid;
            ankle = leg.tip;
            target = leg.target;
            // 记录静止姿态下踝关节相对 motionRoot 的位置 + 旋转（含脚的朝向）
            // 后续每次 Measure 时用它重建 home（跟随 motionRoot 变换）
            restLocal = new Pose(
                reference.InverseTransformPoint(ankle.position),
                Quaternion.Inverse(reference.rotation) * ankle.rotation);
        }

        /// <summary>根据 motionRoot 当前变换重建 home，并重测腿长 / 可达半径。</summary>
        public void Measure(Transform reference, float scale)
        {
            home = new Pose(
                reference.TransformPoint(restLocal.position),
                reference.rotation * restLocal.rotation);

            length = Vector3.Distance(hip.position, knee.position)
                   + Vector3.Distance(knee.position, ankle.position);

            // 当前高度下的水平可达半径：sqrt(length² - height²) - 5mm 安全边距
            float height = hip.position.y - home.position.y;
            safeRadius = Mathf.Max(0f,
                Mathf.Sqrt(Mathf.Max(0f, length * length - height * height)) - 0.005f * scale);
        }

        /// <summary>
        /// 预测落点：从 home 沿 prediction 方向走，若超腿可达则裁剪到可达边缘。
        /// 求解 |origin + t*direction|² = safeRadius²（圆心在 hip、半径 safeRadius）
        /// </summary>
        public Vector3 Predict(Vector3 prediction)
        {
            Vector3 destination = home.position + prediction;
            Vector3 offset = destination - hip.position;

            // 若 3D 与 2D 都在可达范围内，直接返回
            if (offset.sqrMagnitude <= length * length
                && Planar(offset).sqrMagnitude <= safeRadius * safeRadius)
                return destination;

            // 否则沿方向裁剪到安全半径边缘（2D 圆与直线求交）
            Vector3 origin = Planar(home.position - hip.position);    // hip→home 的水平向量
            Vector3 direction = prediction.normalized;
            float along = Vector3.Dot(origin, direction);              // home 在预测方向上的投影
            // 判别式 = along² + R² - |origin|²（从 home 沿 direction 到圆边界的距离）
            float discriminant = along * along + safeRadius * safeRadius - origin.sqrMagnitude;
            // 正根 = 沿 direction 可走的距离（≥0）
            float available = Mathf.Sqrt(Mathf.Max(0f, discriminant)) - along;
            return home.position + direction * Mathf.Clamp(available, 0f, prediction.magnitude);
        }

        /// <summary>瞬移到指定位置（落地时调用）</summary>
        public void Plant(Pose pose)
        {
            swinging = false;
            elapsed = 0f;
            planted = pose;
            target.SetPositionAndRotation(pose.position, pose.rotation);
        }

        /// <summary>腿"够不着"目标时需要下降多少（正值 = 髋太高）</summary>
        public float RequiredDrop()
        {
            Vector3 leg = hip.position - target.position;
            // 水平距离已知时，腿能伸到的最大垂直距离
            float verticalReach = Mathf.Sqrt(
                Mathf.Max(0f, length * length - Planar(leg).sqrMagnitude));
            // 若髋高于这个最大垂直距离 → 需要下降
            return Mathf.Max(0f, leg.y - verticalReach);
        }

        /// <summary>写入 IK target：落地时锁定 planted，摆动时 Lerp + 抛物线弧</summary>
        public void WriteTarget(float dt, float duration, float lift)
        {
            if (!swinging)
            {
                target.SetPositionAndRotation(planted.position, planted.rotation);
                return;
            }

            elapsed += dt;
            float t = Mathf.Clamp01(elapsed / duration);
            if (t >= 1f) { Plant(end); return; }

            // 水平：smoothstep（缓入缓出）
            // 垂直：4t(1-t) 抛物线（起落自然）
            float s = t * t * (3f - 2f * t);
            Vector3 position = Vector3.Lerp(start.position, end.position, s)
                             + Vector3.up * (lift * 4f * t * (1f - t));
            target.SetPositionAndRotation(
                position,
                Quaternion.Slerp(start.rotation, end.rotation, s));
        }
    }

    // ======================================================================
    // 运行时状态
    // ======================================================================
    private RigBuilder builder;
    private Foot left, right, lastStep;
    private Vector3 restSkeletonPosition;      // metarig 的初始 localPosition
    private Vector3 previousPosition;          // 上一帧 motionRoot 位置（用于算速度）
    private Vector3 previousForward;           // 上一帧 motionRoot 前向
    private Vector3 planarVelocity;            // 平滑后的水平速度
    private Vector3 velocityDamping;           // SmoothDamp 缓冲
    private Quaternion predictedTurn;          // 预测的"stepDuration 内转向"
    private float stillTime;                   // 静止持续时间
    private float extraDrop;                   // 额外下沉量（腿够不着时的补偿）
    private bool firstFrame;

    private float Scale => transform.TransformVector(Vector3.up).magnitude;

    // ---- 对外只读 API（供外部弹簧插值/头部脚本读取）----
    public bool LeftSwinging  => left  != null && left.swinging;
    public bool RightSwinging => right != null && right.swinging;
    // 左右脚相对静止位置的前向伸出量（用于弹簧插值）
    public float LeftExtension  => motionRoot.InverseTransformPoint(left.target.position).z  - left.restLocal.position.z;
    public float RightExtension => motionRoot.InverseTransformPoint(right.target.position).z - right.restLocal.position.z;
    public float ForwardSpeed   => Vector3.Dot(planarVelocity, motionRoot.forward) / Scale;

    public event System.Action FeetReset;

    /// <summary>
    /// 体重转移量（供外部动画脚本用）：
    ///   左脚抬起时 → 负值（身体向左偏）
    ///   右脚抬起时 → 正值（身体向右偏）
    ///   4t(1-t) 抛物线，中点为 ±1，两端为 0
    /// </summary>
    public float WeightShift
    {
        get
        {
            if (!LeftSwinging && !RightSwinging) return 0f;
            float t = Mathf.Clamp01((LeftSwinging ? left : right).elapsed / stepDuration);
            return (LeftSwinging ? -1f : 1f) * 4f * t * (1f - t);
        }
    }

    private static Vector3 Planar(Vector3 v) => Vector3.ProjectOnPlane(v, Vector3.up);

    // ======================================================================
    // 生命周期
    // ======================================================================
    private void OnEnable()
    {
        if (!motionRoot) motionRoot = transform;
        builder = GetComponent<RigBuilder>();
        if (!metarig || !leftLeg || !rightLeg || !leftLeg.IsValid() || !rightLeg.IsValid())
        {
            Debug.LogError("Pingu needs metarig and two bound leg constraints.", this);
            enabled = false;
            return;
        }

        // 第一次：记录 restSkeletonPosition 并创建 Foot
        if (left == null)
        {
            restSkeletonPosition = metarig.localPosition;
            left  = new Foot(leftLeg.data,  motionRoot);
            right = new Foot(rightLeg.data, motionRoot);
        }

        // 构建动画图（若还没建好）
        if (!builder.graph.IsValid() && !builder.Build())
        {
            Debug.LogError("Pingu could not build the WalkRig animation graph.", this);
            enabled = false;
            return;
        }

        // 关键：改为手动更新，避免 PlayableGraph 在我们控制目标之前就求解
        builder.graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
        ResetFeet();
    }

    private void OnDisable()
    {
        // 恢复 metarig 位置 + 恢复自动更新
        if (left != null && metarig) metarig.localPosition = restSkeletonPosition;
        if (builder && builder.graph.IsValid())
            builder.graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);
    }

    /// <summary>传送/重生后立即调用：重置所有脚到 home 位置</summary>
    public void ResetFeet()
    {
        if (left == null) return;
        previousPosition = motionRoot.position;
        previousForward  = Planar(motionRoot.forward);
        planarVelocity = velocityDamping = Vector3.zero;
        predictedTurn = Quaternion.identity;
        firstFrame = true;
        stillTime = 0f;
        extraDrop = 0f;
        lastStep = null;
        MeasurePose(Scale);
        left.Plant(left.home);
        right.Plant(right.home);
        FeetReset?.Invoke();
    }

    // ======================================================================
    // 身体下沉 + 脚测量
    // ======================================================================
    private void MeasurePose(float scale)
    {
        // bodySink：让 metarig 下沉，让腿弯曲（静止姿态是直的会看起来像机器人）
        Vector3 sink = -motionRoot.up * (bodySink * scale);
        metarig.localPosition = restSkeletonPosition
                              + metarig.parent.InverseTransformVector(sink);
        left.Measure(motionRoot, scale);
        right.Measure(motionRoot, scale);
    }

    // ======================================================================
    // 速度采样 + 转向预测
    // ======================================================================
    private void SampleMotion(float dt, float scale)
    {
        Vector3 forward  = Planar(motionRoot.forward);
        Vector3 velocity = firstFrame
            ? Vector3.zero
            : Planar(motionRoot.position - previousPosition) / dt;

        bool moving  = velocity.magnitude > 0.001f * scale;
        bool turning = (forward - previousForward).sqrMagnitude > 1e-10f;

        // 本帧的 yaw 变化，外推到 stepDuration 时长（预测一步之后的朝向）
        float yaw = firstFrame ? 0f : Vector3.SignedAngle(previousForward, forward, Vector3.up);
        predictedTurn = Quaternion.AngleAxis(yaw * stepDuration / dt, Vector3.up);

        stillTime = moving || turning ? 0f : stillTime + dt;
        previousPosition = motionRoot.position;
        previousForward  = forward;
        firstFrame = false;

        // 平滑速度（SmoothDamp，帧率无关）
        if (moving)
            planarVelocity = Vector3.SmoothDamp(planarVelocity, velocity,
                ref velocityDamping, velocitySmoothTime, Mathf.Infinity, dt);
        else
            planarVelocity = velocityDamping = Vector3.zero;
    }

    // ======================================================================
    // 目标落点：速度预测 + 转向预测
    // ======================================================================
    private Vector3 Destination(Foot foot)
    {
        // 转向会让"身体上的 home"偏移（foot 相对 motionRoot 的偏移量会被转动）
        // offset = 从 motionRoot 到 foot.home 的水平向量
        Vector3 offset = Planar(foot.home.position - motionRoot.position);
        // predictedTurn * offset - offset = 转向引起的位移增量
        Vector3 lead = planarVelocity * predictionTime
                     + (predictedTurn * offset - offset);
        // Clamp + Predict 双重约束：不超过配置上限，也不超过腿可达范围
        return foot.Predict(Vector3.ClampMagnitude(lead, maxPredictionDistance * Scale));
    }

    // ======================================================================
    // "这脚需要迈吗" 打分：返回 > 1 表示必须迈
    // ======================================================================
    private float Request(Foot foot, float scale)
    {
        // 位置误差：planted 与 home 的水平偏移
        Vector3 offset = foot.planted.position - foot.home.position;

        // 朝向误差：撤掉 rest 朝向，得到"planted 时的 root yaw" vs 当前 root yaw
        Quaternion plantedRoot = foot.planted.rotation * Quaternion.Inverse(foot.restLocal.rotation);
        float yaw = Vector3.Angle(Planar(plantedRoot * Vector3.forward), previousForward);

        // 静止分支：长时间没移动时，用非常严格的阈值，让脚"自然归位"
        if (stillTime >= 0.08f)
            return Mathf.Max(offset.magnitude / (0.003f * scale), yaw / 0.5f);

        // 移动分支：
        //   reserve = 这一步期间身体会移动的距离 + 当前髋脚水平距离
        //            （这脚的支撑半径必须至少这么大才能"撑住"下一步）
        float reserve = planarVelocity.magnitude * stepDuration
                      + Planar(foot.home.position - foot.hip.position).magnitude;
        //   threshold = safeRadius - reserve，但钳制在 [0.001*scale, stepThreshold*scale]
        //              foot 越接近可达边缘，阈值越小（越早迈步）—— 主动约束
        float threshold = Mathf.Clamp(foot.safeRadius - reserve,
                                      0.001f * scale, stepThreshold * scale);
        return Mathf.Max(Planar(offset).magnitude / threshold, yaw / turnThreshold);
    }

    // ======================================================================
    // 步态选择：挑一只脚开始迈步
    // ======================================================================
    private void SelectStep(float scale)
    {
        float l = Request(left,  scale);
        float r = Request(right, scale);
        if (l <= 1f && r <= 1f) return;   // 都不需要迈

        // 默认选"更紧迫的脚"
        Foot next = l > r ? left : right;

        // 两只脚都需要迈（交替优先）
        if (l > 1f && r > 1f)
        {
            // 上次是左脚 → 这次右；上次是右脚 → 这次左
            if (lastStep != null) next = lastStep == left ? right : left;
            // 完全平分 → 默认右（约定俗成）
            else if (Mathf.Abs(l - r) < 0.0001f) next = right;
        }

        // 开始摆动
        next.start = next.planted;
        next.end   = new Pose(Destination(next), next.home.rotation);
        next.elapsed = 0f;
        next.swinging = true;
        lastStep = next;
    }

    // ======================================================================
    // 主循环
    // ======================================================================
    private void LateUpdate()
    {
        float dt    = Time.deltaTime;
        float scale = Scale;

        // ① 沉 bodySink → 重测脚（home / length / safeRadius）
        MeasurePose(scale);

        if (dt > 0f)
        {
            // ② 采样速度 + 转向预测
            SampleMotion(dt, scale);
            // ③ 若无脚在摆动，选一只迈
            if (!left.swinging && !right.swinging) SelectStep(scale);
        }

        // ④ 推进摆动动画（落地时锁 target，摆动时 Lerp + 弧线）
        left.WriteTarget(dt,  stepDuration, stepHeight * scale);
        right.WriteTarget(dt, stepDuration, stepHeight * scale);

        // ⑤ 腿够不着时的额外下降
        //   needed = 两只脚中"要求最高的下降量"
        //   extraDrop = max(needed, extraDrop - 衰减) → 立即响应，缓慢恢复
        //   上限 0.035*scale，防止极端下陷
        float needed = Mathf.Max(left.RequiredDrop(), right.RequiredDrop());
        extraDrop = Mathf.Clamp(
            Mathf.Max(needed, extraDrop - dt * 0.16f * scale),
            0f, 0.035f * scale);
        metarig.position -= Vector3.up * extraDrop;

        // ⑥ 手动推进 PlayableGraph → TwoBoneIK 求解
        builder.Evaluate(dt);
    }

    // ======================================================================
    // 编辑器 Gizmo
    // ======================================================================
    private void OnDrawGizmosSelected()
    {
        if (!Application.isPlaying || left == null || !isActiveAndEnabled) return;
        DrawFoot(left);
        DrawFoot(right);
        // 速度箭头
        Gizmos.color = Color.yellow;
        Vector3 origin = (left.hip.position + right.hip.position) * 0.5f;
        Vector3 tip = origin + planarVelocity;
        Vector3 back = -planarVelocity.normalized * (0.04f * Scale);
        Gizmos.DrawLine(origin, tip);
        Gizmos.DrawLine(tip, tip + Quaternion.AngleAxis(30f, Vector3.up) * back);
        Gizmos.DrawLine(tip, tip + Quaternion.AngleAxis(-30f, Vector3.up) * back);
    }

    private void DrawFoot(Foot foot)
    {
        float size = 0.014f * Scale;
        Gizmos.color = Color.cyan;   Gizmos.DrawWireSphere(foot.home.position,    size);       // home
        Gizmos.color = Color.blue;   Gizmos.DrawSphere    (foot.planted.position, size * 0.7f);// planted
        Gizmos.color = Color.magenta;Gizmos.DrawWireCube  (foot.swinging ? foot.end.position : Destination(foot),
                                                           Vector3.one * (2f * size));         // 目标/预测
        Gizmos.color = new Color(1,1,1,0.35f);
        Gizmos.DrawWireSphere(foot.hip.position, foot.length);                                 // 腿长范围
        float distance = Vector3.Distance(foot.hip.position, foot.target.position);
        Gizmos.color = distance > foot.length ? Color.red : Color.green;                       // 超伸警告
        Gizmos.DrawLine(foot.hip.position, foot.target.position);
    }
}