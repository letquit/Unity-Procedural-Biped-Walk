using UnityEngine;
using UnityEngine.Serialization;

/// <summary>
/// 身体/翅膀/脚趾/头部的次级运动层。
/// 在 PinguProceduralWalk 解算完腿和脚之后执行（DefaultExecutionOrder=10100）。
///
/// 数据来源：读 PinguProceduralWalk 的公共 API
///   · LeftExtension / RightExtension : 左右脚的"前伸量"（驱动脚趾抬起 + 翅膀摆动）
///   · WeightShift                     : 体重转移量（驱动侧倾 + 起伏）
///   · ForwardSpeed                    : 前向速度（驱动前倾）
///   · FeetReset 事件                  : 复位所有次级运动
///
/// 关键约束：spine 不是大腿链的祖先，所以旋转/移动 spine 不会拖动着地的脚。
/// </summary>
[DefaultExecutionOrder(10100)]                 // 在 PinguProceduralWalk（10000）之后
[DisallowMultipleComponent]
[RequireComponent(typeof(PinguProceduralWalk))] // 必须有 walk 才有数据可读
public sealed class PinguSecondaryMotion : MonoBehaviour
{
    [Header("Pingu skeleton")]
    [SerializeField] private Transform spine;                 // 上半身根（旋转它影响上半身，不影响腿）
    [SerializeField] private Transform leftArm, rightArm;     // 左右翅膀/手臂
    [SerializeField] private Transform leftToe, rightToe;     // 左右脚趾
    [SerializeField] private Transform head;                  // 头部（被阻尼控制的变换）
    [SerializeField] private Transform headRest;              // 头部的"静止参考"（与 head 同级、不被 head 影响）

    [Header("Body and flippers")]
    [SerializeField, Range(0, 12)]      private float forwardLean = 6f;    // 最大前倾角度（度）
    [SerializeField, Range(0, 10)]      private float sideLean    = 4.5f;  // 最大侧倾角度（度）
    [SerializeField, Range(0, 0.04f)]   private float bobHeight   = 0.016f;// 垂直起伏（米）
    [SerializeField, Range(0, 20)]      private float armSwing    = 8f;    // 最大翅膀摆动角度（度）

    [Header("Toe lift")]
    [SerializeField] private bool liftToes = true;                          // 是否启用脚趾抬起
    [SerializeField, Min(0.001f)] private float extensionForFullLift = 0.16f; // 达到最大抬脚的"前伸量"
    [SerializeField, Range(0, 35)] private float maxToeAngle = 12f;         // 脚趾最大抬起角度（度）

    [Header("Head")]
    [FormerlySerializedAs("followWithHead")]     // 字段改名的迁移兼容（保留旧序列化名）
    [SerializeField] private bool headInertia = true;   // 是否启用头部惯性（否则直跟 headRest）
    [SerializeField, Min(0)] private float rotationLag = 0.05f;   // 头部旋转的"滞后时间常数"
    [SerializeField, Min(0)] private float positionLag = 0.025f;  // 头部位置的"滞后时间常数"

    // ---- 运行时状态 ----
    private PinguProceduralWalk walk;
    private Pose spineRest;                     // spine 的静止 local position + rotation
    private Pose dampedHead;                    // 头部被阻尼后的世界 pose
    private Quaternion leftArmRest, rightArmRest;      // 左右翅膀的静止 local rotation
    private Quaternion leftToeRest, rightToeRest;      // 左右脚趾的静止 local rotation
    private Vector3 leftArmAxis, rightArmAxis;  // 翅膀摆动的轴（在 arm.parent 的局部空间）
    private float lean, roll, bob, swing;       // 4 个平滑后的运动量

    // ======================================================================
    // 启用：捕获静止状态 + 订阅 FeetReset
    // ======================================================================
    private void OnEnable()
    {
        if (!spine || !leftArm || !rightArm || !leftToe || !rightToe || !head || !headRest)
        {
            Debug.LogError("Pingu needs the spine, flippers, toes, head and its independent rest reference.", this);
            enabled = false;
            return;
        }

        walk = GetComponent<PinguProceduralWalk>();

        // 捕获所有静止姿态（local 空间，方便后续在此基础上叠加）
        spineRest    = new Pose(spine.localPosition, spine.localRotation);
        leftArmRest  = leftArm.localRotation;
        rightArmRest = rightArm.localRotation;
        leftToeRest  = leftToe.localRotation;
        rightToeRest = rightToe.localRotation;

        // 翅膀摆动轴：世界"右"方向，转换到 arm.parent 的局部空间
        // 注意：轴在 arm.parent 的局部空间，所以会"跟着"父级旋转——spine 倾斜时轴也倾斜，
        // 但相对于 spine 的摆动语义（前后摆）保持不变。
        leftArmAxis  = leftArm.parent.InverseTransformDirection(transform.right);
        rightArmAxis = rightArm.parent.InverseTransformDirection(transform.right);

        // 订阅 walk 的复位事件（传送/重生时同步复位）
        walk.FeetReset += ResetPose;
        ResetPose();
    }

    private void OnDisable()
    {
        if (!walk) return;
        walk.FeetReset -= ResetPose;
        ResetPose();   // 禁用时恢复到静止态（避免残留 lean/swing）
    }

    // ======================================================================
    // 复位：所有运动量归零 + 所有部件回到静止
    // ======================================================================
    private void ResetPose()
    {
        lean = roll = bob = swing = 0f;
        spine.SetLocalPositionAndRotation(spineRest.position, spineRest.rotation);
        leftArm.localRotation  = leftArmRest;
        rightArm.localRotation = rightArmRest;
        leftToe.localRotation  = leftToeRest;
        rightToe.localRotation = rightToeRest;
        // 头部阻尼状态归到 headRest
        dampedHead = new Pose(headRest.position, headRest.rotation);
        head.SetPositionAndRotation(dampedHead.position, dampedHead.rotation);
    }

    // ======================================================================
    // 主循环：读 walk 数据 → 驱动次级运动
    // ======================================================================
    private void LateUpdate()
    {
        if (!walk.isActiveAndEnabled) return;
        float dt = Time.deltaTime;

        // ---- 读 walk 的公共 API ----
        float left  = walk.LeftExtension;    // 左脚前伸量
        float right = walk.RightExtension;   // 右脚前伸量

        // ---- 脚趾：按前伸量抬起 ----
        leftToe.localRotation  = ToeRotation(leftToeRest,  left);
        rightToe.localRotation = ToeRotation(rightToeRest, right);

        // ---- 身体：基于"左右前伸差"（跨步幅）驱动 ----
        UpdateBody(dt, left - right);

        // ---- 头部：阻尼跟随 headRest ----
        UpdateHead(dt);
    }

    // ======================================================================
    // 脚趾抬起：前伸量 → 抬起角度（在本地 X 轴上旋转）
    // ======================================================================
    private Quaternion ToeRotation(Quaternion rest, float extension)
    {
        if (!liftToes) return rest;
        // InverseLerp(0, extensionForFullLift, extension) → 归一化 [0,1]
        // extension = 0（脚未前伸）→ lift = 0（脚趾平放）
        // extension ≥ extensionForFullLift（前伸够多）→ lift = 1（脚趾抬满）
        float lift = Mathf.InverseLerp(0f, extensionForFullLift, extension);
        // 绕本地 X 轴旋转（约定：local X = 右，绕 X 转 = 抬起/放下）
        return rest * Quaternion.AngleAxis(maxToeAngle * lift, Vector3.right);
    }

    // ======================================================================
    // 身体更新：前倾 / 侧倾 / 起伏 / 翅膀摆动
    // ======================================================================
    private void UpdateBody(float dt, float stride)
    {
        // 四个运动量都平滑：用指数 Blend(dt, 各自的时间常数)
        // 时间常数越小 → 越灵敏；越大 → 越"重"
        float shift = walk.WeightShift;   // 体重转移：-1~+1（左/右）

        // 前倾：跟 ForwardSpeed（-1~1）→ 最大 forwardLean 度
        lean  = Mathf.Lerp(lean,  Mathf.Clamp(walk.ForwardSpeed, -1f, 1f) * forwardLean, Blend(dt, 0.12f));
        // 侧倾：跟 WeightShift → 最大 sideLean 度
        roll  = Mathf.Lerp(roll,  shift * sideLean, Blend(dt, 0.055f));
        // 起伏：|shift| 是抛物线（0→1→0），中步最大 → 身体微微抬起
        bob   = Mathf.Lerp(bob,   Mathf.Abs(shift) * bobHeight, Blend(dt, 0.035f));
        // 翅膀摆动：跟 stride（= left - right）→ 左右翅膀反向摆动
        swing = Mathf.Lerp(swing, Mathf.Clamp(stride / 0.2f, -1f, 1f) * armSwing, Blend(dt, 0.06f));

        // ---- spine 的位移（bob 转为 spine.parent 局部空间）----
        // 注意：spine 是上半身根，移动/旋转它不会移动着地的脚（因为 spine 不是腿的祖先）
        Vector3 lift = spine.parent.InverseTransformVector(
            transform.TransformVector(Vector3.up * bob));
        // spine 的目标 local pos = 静止 pos + lift
        // spine 的目标 local rot = 静止 rot × Euler(pitch=lean, yaw=0, roll=roll)
        //   在 spine 的本地坐标系中绕 X 轴前倾、绕 Z 轴侧倾
        spine.SetLocalPositionAndRotation(
            spineRest.position + lift,
            spineRest.rotation * Quaternion.Euler(lean, 0, roll));

        // ---- 翅膀：绕"世界右方向（转 parent 局部）"轴摆 ----
        // 左右反向：stride 增大（左脚更前）→ 左臂 +swing、右臂 -swing
        // 这是"左侧肢体对侧摆"的正确步态（左脚前 → 右臂前）
        leftArm.localRotation  = Quaternion.AngleAxis(swing,  leftArmAxis)  * leftArmRest;
        rightArm.localRotation = Quaternion.AngleAxis(-swing, rightArmAxis) * rightArmRest;
    }

    // ======================================================================
    // 头部阻尼（惯性）：
    //   位置：用 (dampedHead - headRest) × retention 的"延迟偏移"语义
    //   旋转：用 Slerp 保持单位四元数在球面上
    //   · headRest 是 head 的兄弟节点 → 读它不受 head 自身影响（无反馈循环）
    //   · headInertia = false → 直接 snap 到 headRest
    // ======================================================================
    private void UpdateHead(float dt)
    {
        if (headInertia)
        {
            // ---- 旋转：Slerp 向 headRest.rotation 收敛 ----
            // Blend(dt, rotationLag) = 1 - exp(-dt/tau) → 帧率无关的指数平滑
            dampedHead.rotation = Quaternion.Slerp(dampedHead.rotation, headRest.rotation,
                                                    Blend(dt, rotationLag));

            // ---- 位置：按"与 headRest 的偏离"衰减 ----
            //   lag = (dampedHead.position - headRest.position) × (1 - Blend)
            //        = 上一次偏移 × retention（retention < 1 → 衰减）
            //   新位置 = headRest.position + clamped_lag
            //   等价于 Slerp 的线性版（位置是向量，不需要单位球面约束）
            Vector3 lag = (dampedHead.position - headRest.position)
                        * (1f - Blend(dt, positionLag));
            // 最大滞后：8mm（按 Scale 缩放）—— 防止传送时头"甩飞"
            float maxLag = transform.TransformVector(Vector3.up * 0.008f).magnitude;
            dampedHead.position = headRest.position + Vector3.ClampMagnitude(lag, maxLag);
        }
        else
        {
            // 关闭惯性：直接跟 headRest
            dampedHead = new Pose(headRest.position, headRest.rotation);
        }
        // 应用到 head（世界空间）
        head.SetPositionAndRotation(dampedHead.position, dampedHead.rotation);
    }

    // ======================================================================
    // 帧率无关的指数平滑系数
    //   1 - exp(-dt/seconds)：dt 越大越接近 1；seconds=0 时返回 1（直接 snap）
    //   等价于"时间常数 seconds 的指数衰减"
    // ======================================================================
    private static float Blend(float dt, float seconds)
        => seconds <= 0f ? 1f : 1f - Mathf.Exp(-dt / seconds);
}