# Pingu 场景控制、第三人称镜头与程序化步态

打开 `Assets/Scenes/Christmas_Cabin_Scene.unity`。在 Hierarchy 选中场景根节点 `Pingu`，在 Scene 视图打开 Gizmos。`Pingu Model` 是挂有 `PinguMovement`、`PinguProceduralWalk` 和 `PinguSecondaryMotion` 的模型实例。

## 移动与跟随

- **Scene 视图**　`Pingu` 是位于胸前的独立控制点，标记为 `EditorOnly`。按 W 拖动 XZ 平面，按 E 旋转绿色 Y 轴圆环。编辑模式下模型同步摆放，进入 Play Mode 后会迈步跟上。位置和朝向分别跟随，支持侧移、倒退和原地转身。高度由 `terrain` 的 MeshCollider 决定。
- **Game 视图**　聚焦后直接移动鼠标即可水平环绕、上下俯仰。左键点击地面不会驱动角色。键盘或手柄接管时，控制点同步到企鹅胸前，松键后停在当前位置。
- 在 Game 视图按 W / ↑ 沿角色朝向前进，按 S / ↓ 保持朝向倒退。按住 A / ← 或 D / → 可原地连续左转或右转，松键即停。组合前后键和左右键可以边走边转，松开左右键后沿当前朝向继续移动。
- 手柄左摇杆以开始拨动时的镜头朝向为基准。摇杆回中后再次拨动时，使用新的镜头朝向。
- `PinguMovement` 的移动速度为 1.2 m/s，最大转速为 150°/s。`Pingu Chase Camera` 的 Cinemachine Orbital Follow 围绕模型上方 1.25 m 的点旋转，半径约 6.12 m，俯仰范围 −7° 到 64°。`Lock To Target With World Up` 让镜头跟着角色转向，并保留鼠标选定的相对视角。可在 Input Axis Controller 的 `Look Orbit X` 和 `Look Orbit Y` 调节灵敏度。两轴绑定 `Player/Look`，Gain 为 0.18、−0.14，勾选 Cancel Delta Time。

## 绑定与校准

1. 从 `Assets/Models/Pingu.fbx` 创建场景实例，保留 Generic / No Avatar。根节点添加 `Animator`、`RigBuilder` 和 `PinguProceduralWalk`。Animator 设为 Normal、Always Animate，关闭 Apply Root Motion，Controller 留空。
2. 先以 `Noot` 在静态姿态下的脚底顶点对齐地面。当前场景按可见雪地网格定位，根位置约为 `(-3, 7.396278, 24)`，朝向 Y 轴 61.42°。地形 BoxCollider 顶面高于可见雪地，不能用它的顶面校准这里的脚底。缩放 1 时，脚骨枢轴高于最低脚底点约 0.0853 m。
3. 在根下创建 `WalkRig`，添加 `Rig`，注册到 RigBuilder 的一个启用层。两个子物体各添加 `Two Bone IK Constraint`。每个 Target 和 Hint 都是对应约束物体的直接子物体。

| 约束物体 | Root | Mid | Tip | Target | Hint |
| --- | --- | --- | --- | --- | --- |
| LeftLegIK | thigh.L | shin.L | foot.L | LeftFootTarget | LeftKneeHint |
| RightLegIK | thigh.R | shin.R | foot.R | RightFootTarget | RightKneeHint |

4. 将目标的世界位置、旋转复制自各自的 `foot`，保留外八。将膝点投影到髋踝连线，从膝点沿背离投影的方向再延伸 0.4 m 放置 Hint。近共线时，使用模型局部左 `(0.105, 0, -1)`、右 `(-0.105, 0, -1)` 的归一化方向。Rig、约束、位置、旋转和 Hint 权重均设 1，两项 Maintain Target Offset 均关闭。
5. 步态组件的 Motion Root 指向 `Pingu Model`，Metarig 指向其子节点 `metarig`，Left Leg、Right Leg 指向表中约束。在 `metarig` 添加 `Rig Transform`，让动画图读取当帧骨架高度。运行时先记录踝关节相对根的静态位姿，再从 `metarig` 初始局部位置施加下沉。急换方向时按实际髋踝距离额外下沉最多 0.035 m，随后逐渐恢复。停止后会按三维误差补步。
6. 外部移动和转向应在步态的 `LateUpdate` 之前完成。组件执行顺序为 10000，在默认顺序的 `TurnTowardController.LateUpdate` 之后写入世界目标，并调用一次手动模式的 `RigBuilder.Evaluate`。传送、重生或改变整体缩放后，在同一帧先更新根变换，再调用 `walk.ResetFeet()`。

## 上身、头部和脚趾

`PinguSecondaryMotion` 在执行顺序 10100 读取步态并更新姿势。`spine.001` 位于双腿骨链之外，带动身体前倾、向支撑脚侧倾和上下起伏。模型实例的 `upper_arm.L/R` 分别绕模型前轴内收 16°，`forearm.L/R` 再内收 6°。手臂以此为基准反向摆动，停止时回到下垂姿势。

- `Lift Toes` 控制左右脚趾上翘。每只脚用当前 Target 相对站姿的局部 Z 前伸量，从 0 到 0.16 m 映射至 0° 到 12°。绕 `toe.L/R` 局部 +X 旋转，末端只用于校验方向。实测 12° 时两侧末端各抬升 0.0528 m。
- `Head Inertia` 控制头部惯性。`HeadRest` 与 `spine.006` 同为 `spine.003` 的子节点，局部位姿取自静态头骨。头部只跟随身体带动的 `HeadRest`，转动镜头时可以从各个角度观察同一姿势。`Rotation Lag` 为 0.05 s，`Position Lag` 为 0.025 s，颈部位置偏移限制在约 8 mm。关闭后头部保持相对身体的静态姿势。
- 蒙皮校验时将 `spine.006` 单独旋转 8°。`Noot` 的 2,349 个顶点中有 786 个移动超过 1 mm，最低受影响高度为模型局部 1.926 m。1.9 m 以下躯干顶点的位移为零。

## Inspector 调节

| 参数 | 初值 | 作用 |
| --- | --- | --- |
| Body Sink | 0.078 m | 降低骨架，增加膝盖弯曲余量 |
| Step Threshold | 0.055 m | 支撑点与自然位置的水平偏差阈值，可达余量不足时提前换步 |
| Step Duration | 0.10 s | 一次摆动的时长 |
| Step Height | 0.035 m | 抛物线抬脚的最大附加高度 |
| Turn Threshold | 20° | 自上次锁定姿态以来的根偏航误差阈值，距离超限也会触发 |
| Prediction Time | 0.132 s | 将平滑后的水平速度换算成预测位移，再叠加单步转向产生的脚踝位移 |
| Max Prediction Distance | 0.16 m | 限制预测偏移，随后按髋踝距离再裁剪 |
| Velocity Smooth Time | 0.035 s | 速度滤波的响应时间，减小后转向反应更快 |

以上距离基于整体统一缩放 1。腿长实测 0.38170 m，下沉后髋踝高差约 0.30312 m，水平半径约 0.232 m，计算落点时再留 0.005 m。提高移动速度时，先观察支撑腿是否超距，优先缩短单步时间或降低移动速度。脚踝保持初始相对高度，坡面、台阶和跳跃需要独立的落地高度或离地控制。

## 复测方法

在 Play Mode 选中 `Pingu Model`。青色空心球表示自然站位，蓝色实心球表示上次锁定点，洋红线框盒表示预测点或本步固定终点，白色球面表示腿长，黄色箭头表示平滑后的速度。髋到目标的连线在可达时为绿色，超出腿长时为红色。

1. 静止观察两秒。单腿校验可在暂停步态更新后将左 Target 上移 0.02 m，手动求值一次并还原目标。检查左膝朝模型局部负 Z 弯曲、右脚保持原位，随后调用 `ResetFeet()` 再继续。
2. 单独复测步态时，先禁用 `PinguMovement`。用外部脚本在 `Update` 里执行 `root.position += root.forward * (0.25f * Time.deltaTime)`，持续三秒，停两秒。将方向替换为 `-root.forward`、`root.right` 分别复测倒退和侧移。原地转向使用 `root.Rotate(Vector3.up, 30f * Time.deltaTime, Space.World)` 持续三秒。
3. 急停测试在前进第 89 帧后立刻停止驱动。观察在途脚落地、补步收脚、随后两脚保持静止。传送测试将世界位置增加 `(4, 0.5, -3)`、偏航增加 117°，随即调用 `ResetFeet()`。检查首帧双脚直接回到新站位。
4. 在 `LateUpdate` 求值完成后采样。以 `LeftSwinging` 和 `RightSwinging` 判断支撑期，在刚落地时保存 Target 的世界位姿，持续记录到下一次抬脚前的最大偏差。脚骨误差按每帧 `Vector3.Distance(foot.position, target.position)` 和 `Quaternion.Angle(foot.rotation, target.rotation)` 计算。若目标稳定而脚骨误差偏大，依次检查红色超距线、下沉量、Hint 方向及图求值顺序。

## 控制点、镜头与姿势复测

使用同一场景和脚本的工程副本，在 Play Mode 以 30 和 60 FPS 分别执行 21 个阶段，两轮均通过。独立控制点侧移 0.48 m 时角色朝向固定，旋转 95° 时角色原地跟转 95°。同时移动并转向 −70° 后，位置及角度误差在采样精度内为零。按 D 三秒累计转过 450°。鼠标输入 `(300, -60)` 像素时，镜头水平旋转约 54°、俯仰变化约 8.4°，头部相对站姿的转角峰值为 0°。角色以 150°/s 转身时，头部相对身体的滞后峰值约 5.6° 至 6.7°，停止转身约 0.27 s 后偏差小于 0.5°。

测试覆盖单击地面静止、键盘接管、急停、单独关闭脚趾或头部、传送重置。支撑脚目标漂移峰值为 0.0002 mm，脚骨与目标的位置误差峰值为 0.0039 mm，双脚同时摆动和腿部超距均为 0 帧。

## 初版低速步态实测记录（0.25 m/s）

Unity 6000.6.4f1，Animation Rigging 6.6.0。原场景用 MCPforUnity 验证单腿和初始接触。七项连续运动使用同一场景和脚本的独立工程副本，在 Play Mode 以固定 60 FPS 采样。下表位置误差单位为毫米，按左右脚分别记录峰值，步数包含停止后的补步。

| 工况 | 左 / 右步数 | 左 / 右目标漂移 mm | 左 / 右脚骨误差 mm |
| --- | --- | --- | --- |
| 静止 | 0 / 0 | 0 / 0 | 0.0020 / 0 |
| 直行 | 5 / 6 | 0 / 0 | 0.0023 / 0.0023 |
| 倒退 | 6 / 5 | 0 / 0 | 0.0022 / 0.0020 |
| 侧移 | 5 / 6 | 0 / 0 | 0.0026 / 0.0024 |
| 原地转向 | 7 / 6 | 0 / 0.0002 | 0.0026 / 0.0026 |
| 急停 | 3 / 3 | 0 / 0 | 0.0046 / 0.0022 |
| 传送 | 0 / 0 | 0 / 0 | 0.0012 / 0 |

七项共 1,649 帧，双脚同时摆动 0 帧，超距峰值 0，角度误差在采样精度内为 0°。急停后约 0.45 s 站稳，最后一秒无补步。原场景左目标上移 0.02 m 时右脚漂移为 0，初始左右脚底与可见地面高度差均小于 0.002 mm。另验证了零帧时长下锁脚、组件重新启用和 0.5 倍、2 倍统一缩放后的静止对齐。
