using UnityEngine;
using UnityEngine.InputSystem;   // 新 Input System

/// <summary>
/// 锚点移动器：在行走 Rig（Two Bone IK / Multi-Aim）采样之前，把模型 body 移到正确位置/朝向。
/// 编辑器里通过 Scene handle（followTarget）拖动预览；运行时用 Input System 控制。
/// 三种控制源按优先级覆盖：
///   ① 玩家输入（键盘 WASD / 摇杆）→ 直接驱动
///   ② followTarget 变化 → 角色追向它（可作为脚本路径 / 动画驱动 / 编辑器预览）
///   ③ 无输入且 followTarget 未动 → 静止
/// "The Scene handle is stripped in builds"：编辑器 Undo / Gizmo 相关代码在构建时被剥离。
/// </summary>
[ExecuteAlways, DisallowMultipleComponent]   // 编辑器也执行；只允许一个
public sealed class PinguMovement : MonoBehaviour
{
    [SerializeField] private Camera viewCamera;         // 摇杆输入参考的相机
    [SerializeField] private Transform followTarget;    // Scene handle / 脚本跟随目标
    [SerializeField] private MeshCollider walkSurface;  // 可行走表面（射线检测）
    [SerializeField, Min(0f)] private float moveSpeed = 1.2f;      // 前进速度
    [SerializeField, Min(1f)] private float turnSpeed = 150f;      // 转向速度（度/秒）

    private PlayerInputActions controls;     // 新 Input System 生成的动作资源
    private Vector3 stickForward;            // 摇杆基准方向（锁定在起始帧的相机前方）
    private float groundOffset;              // 角色相对地面的高度偏移（保留初始值）
    private Pose lastControl;                // 上次 followTarget 的 pose（用于检测变化）
    private bool following;                  // 当前是否在追 followTarget

    // ======================================================================
    // 启用：初始化
    // ======================================================================
    private void OnEnable()
    {
        // 记录角色当前相对地面的高度偏移
        // 之后移动时，Y 永远 = ground.point.y + groundOffset，保持"悬空高度"
        if (TryGetGround(transform.position, out var ground))
            groundOffset = transform.position.y - ground.point.y;

        // 记录 followTarget 当前 pose，供后续变化检测
        if (followTarget) lastControl = ControlPose();

        // 编辑器非播放模式到此为止（后续运行时逻辑不执行）
        if (!Application.IsPlaying(gameObject)) return;

        // 运行时初始化
        if (!viewCamera) viewCamera = Camera.main;
        controls = new PlayerInputActions();
        controls.Player.Move.Enable();
        stickForward = Vector3.zero;
        // 首次启用时若 followTarget 存在，先追向它（之后首次输入会取消）
        following = followTarget;
    }

    private void OnDisable()
    {
        if (controls == null) return;
        controls.Player.Move.Disable();
        controls.Dispose();
        controls = null;
    }

    // ======================================================================
    // 每帧更新
    // ======================================================================
    private void Update()
    {
        // ---------- 编辑器预览路径（非播放模式）----------
#if UNITY_EDITOR
        if (!Application.IsPlaying(gameObject))
        {
            // 拖 followTarget 时，把角色"瞬移"过去
            if (followTarget && ReadControlChange())
            {
                // 支持 Undo / Prefab 持久化
                UnityEditor.Undo.RecordObject(transform, "Move Pingu with Scene control");
                // 旋转直接对齐（编辑器里不需要平滑）
                transform.rotation = lastControl.rotation;
                // 位置用 Translate（内含地面吸附）
                Translate(lastControl.position - Horizontal(transform.position));
                UnityEditor.PrefabUtility.RecordPrefabInstancePropertyModifications(transform);
            }
            return;
        }
#endif

        // ---------- 运行时路径 ----------
        if (Time.deltaTime <= 0f) return;   // 暂停时不移动

        InputAction move = controls.Player.Move;
        Vector2 input = Vector2.ClampMagnitude(move.ReadValue<Vector2>(), 1f);

        // ===== 有输入：输入优先 =====
        if (input.sqrMagnitude > 0.0001f)
        {
            following = false;   // 输入会取消"追 followTarget"

            // 根据激活的设备判断输入方案
            //   Keyboard → 离散模式（x=转向、y=前后）
            //   其它（摇杆）→ 模拟模式（方向相对相机）
            if (move.activeControl?.device is Keyboard)
            {
                stickForward = Vector3.zero;   // 键盘不需要"锚定方向"
                MoveWithKeyboard(input);
            }
            else MoveWithStick(input);

            // 如果存在 followTarget，把它同步到角色位置
            //   · 1.25 是"手柄高度"（角色基础位置 + 1.25）
            //   · 之后 lastControl 也同步，避免立刻触发"追 followTarget"
            if (followTarget)
            {
                followTarget.SetPositionAndRotation(
                    transform.TransformPoint(Vector3.up * 1.25f), transform.rotation);
                lastControl = ControlPose();
            }
            return;
        }

        // ===== 无输入：followTarget 优先 =====
        stickForward = Vector3.zero;
        if (!followTarget) return;

        // 检测 followTarget 是否被"外部"移动（比如脚本 / 动画驱动）
        if (ReadControlChange()) following = true;
        if (!following) return;

        // 追 followTarget：
        //   delta = target - 当前水平位置
        //   速度由 TurnTowards 返回（受角度影响）
        //   Translate 内部做地面吸附
        Vector3 delta = lastControl.position - Horizontal(transform.position);
        float speed = TurnTowards(lastControl.rotation);
        Translate(Vector3.ClampMagnitude(delta, speed * Time.deltaTime));

        // 是否还要继续追：
        //   位置没到 或 朝向没对齐 → 继续
        following = Horizontal(transform.position) != lastControl.position
                 || HeadingChanged(transform.rotation, lastControl.rotation);
    }

    // ======================================================================
    // followTarget 的"控制 pose"：只关心 XZ 位置与水平朝向
    //   · 1.25 的高度不进 control（投影到水平面）
    //   · followTarget 的 forward 投影到水平面；朝向退化为当前朝向
    // ======================================================================
    private Pose ControlPose()
    {
        Vector3 forward = Horizontal(followTarget.forward);
        return new Pose(
            Horizontal(followTarget.position),
            forward.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(forward) : transform.rotation);
    }

    // ======================================================================
    // 检测 followTarget 是否变化（位置或朝向）
    // ======================================================================
    private bool ReadControlChange()
    {
        Pose pose = ControlPose();
        if (pose.position == lastControl.position
            && !HeadingChanged(pose.rotation, lastControl.rotation)) return false;
        lastControl = pose;
        return true;
    }

    // ======================================================================
    // 键盘输入：x=转向（绕 Y 轴），y=前进/后退
    //   · input.x 取 sign → 按键触发满速转向
    //   · input.y 沿 transform.forward 平移
    //   · 转向与前进独立（可以边走边转）
    // ======================================================================
    private void MoveWithKeyboard(Vector2 input)
    {
        // x 转向（Keyboard composite 会自动归一化斜向，但这里取 sign 仍是满速）
        if (input.x != 0f)
            transform.Rotate(Vector3.up, Mathf.Sign(input.x) * turnSpeed * Time.deltaTime, Space.World);
        // y 前进/后退（forward 投影 + normalize 再乘 y，可以负向后退）
        if (input.y != 0f)
            Translate(Horizontal(transform.forward).normalized * (input.y * moveSpeed * Time.deltaTime));
    }

    // ======================================================================
    // 摇杆输入：方向相对相机
    //   stickForward 锁定在"起始帧的相机前方"，之后不随相机旋转
    //   direction = stickForward × y + right × x
    //   转向朝 direction，移动沿 direction（速度受转角影响）
    // ======================================================================
    private void MoveWithStick(Vector2 input)
    {
        // 起始帧锁定相机前方为"前"
        if (stickForward == Vector3.zero)
            stickForward = viewCamera ? Horizontal(viewCamera.transform.forward).normalized : Vector3.forward;

        // right = up × forward
        Vector3 direction = stickForward * input.y + Vector3.Cross(Vector3.up, stickForward) * input.x;
        float speed = TurnTowards(Quaternion.LookRotation(direction));
        Translate(direction * (speed * Time.deltaTime));
    }

    // ======================================================================
    // 转向目标 + 返回按转角缩放的速度
    //   · RotateTowards：转向
    //   · 速度 = moveSpeed × Lerp(1, 0.4, angle/15°)
    //       角度 0°    → 1.0 × moveSpeed
    //       角度 7.5°  → 0.7 × moveSpeed
    //       角度 ≥15°  → 0.4 × moveSpeed
    //
    // 含义："Reserve reach for the outside leg during combined movement and turning"
    //   转向时身体一侧（外腿）的脚要伸更远才能跟上。同时前进时，如果速度过快，
    //   外腿可能够不到落点。所以用"降速"给外腿留出追赶空间。
    //   这是把"移动控制"与"步态约束"软耦合的设计——控制器知道自己影响步态。
    // ======================================================================
    private float TurnTowards(Quaternion facing)
    {
        transform.rotation = Quaternion.RotateTowards(transform.rotation, facing, turnSpeed * Time.deltaTime);
        return moveSpeed * Mathf.Lerp(1f, 0.4f, Quaternion.Angle(transform.rotation, facing) / 15f);
    }

    // ======================================================================
    // 位移 + 地面吸附
    //   · 只在 walkSurface 有效时做 Y 修正
    //   · 射线打不到地面 → 不改位置（保持当前）
    //   · 打到了 → Y 设为 ground.point.y + groundOffset（保留悬空高度）
    // ======================================================================
    private void Translate(Vector3 displacement)
    {
        if (displacement == Vector3.zero) return;
        Vector3 next = transform.position + displacement;
        if (walkSurface)
        {
            if (!TryGetGround(next, out var hit)) return;   // 打不到 → 不动
            next.y = hit.point.y + groundOffset;            // 只改 Y，XZ 保持
        }
        transform.position = next;
    }

    // ======================================================================
    // 从 point 向下打射线找地面
    //   · 起点 y 取 walkSurface AABB 顶 + 1（避免 point 本身在地面下）
    //   · 距离 bounds.size.y + 2（覆盖整个 AABB）
    //   · 用 MeshCollider.Raycast（在网格表面而非包围盒上）更准
    // ======================================================================
    private bool TryGetGround(Vector3 point, out RaycastHit hit)
    {
        hit = default;
        if (!walkSurface) return false;
        Bounds bounds = walkSurface.bounds;
        point.y = bounds.max.y + 1f;
        return walkSurface.Raycast(new Ray(point, Vector3.down), out hit, bounds.size.y + 2f);
    }

    // ======================================================================
    // 编辑器可视化：显示 followTarget 箭头 + 从"手柄位置"到 followTarget 的虚线
    // ======================================================================
#if UNITY_EDITOR
    private void OnDrawGizmos()
    {
        if (!followTarget || !Camera.current || Camera.current.cameraType != CameraType.SceneView) return;
        using (new UnityEditor.Handles.DrawingScope(new Color(1f, 0.64f, 0.08f)))
        {
            UnityEditor.Handles.ArrowHandleCap(0, followTarget.position, followTarget.rotation, 1f, EventType.Repaint);
            // 手柄位置 = 角色基础位置 + 1.25（和 Update 里设置 followTarget 的位置一致）
            UnityEditor.Handles.DrawDottedLine(transform.TransformPoint(Vector3.up * 1.25f), followTarget.position, 5f);
        }
    }
#endif

    // ======================================================================
    // 工具函数
    // ======================================================================
    // 投影到水平面（Y=0）
    private static Vector3 Horizontal(Vector3 v) => new Vector3(v.x, 0f, v.z);
    // 朝向是否变化：比较世界前向向量（Unity 的 != 用近似比较，非严格 float 相等）
    private static bool HeadingChanged(Quaternion a, Quaternion b) => a * Vector3.forward != b * Vector3.forward;
}