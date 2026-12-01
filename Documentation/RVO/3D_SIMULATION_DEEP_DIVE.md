# 3D 仿真核心详解：从地图预处理到寻路、避障与拥塞恢复

本文只讲项目的 **Full3D 仿真主线**。以 2026-10-28 读取的工作区源码和 Reef 场景资产为依据，起始 Git 提交为 `335698e`。渲染、材质、鱼的动画和 GPU 绘制不在本文范围内；只在最后说明仿真向外提供什么数据。

阅读时，把每个 agent 想成一个有位置、速度、半径和目标点的球体。球体可以沿 XYZ 任意方向运动，每个固定时间步选择一次速度。本文中的“动态避障”主要指运动球体之间的避让；礁石等环境障碍在运行期间是静态的。

本文核对了实现和已有测试源码，**没有重新运行 Unity 测试或性能基准**。涉及历史测量的数字会单独注明来源。

阅读导航：

- [1. 整个系统究竟在解决什么](#overview)
- [2. 参数与当前场景](#configuration)
- [3. 数据组织、所有权和双缓冲](#buffers)
- [4. 启动、固定时钟与一次 Tick](#tick)
- [5. 静态地图的离线预处理](#bake)
- [6. BVH 与连续静态几何查询](#bvh)
- [7. 路径请求和预算调度](#requests)
- [8. A* 的图、堆和搜索状态](#astar)
- [9. 分层、启发式、缓存与 Burst 优化](#optimization)
- [10. 路径平滑与路径跟随](#following)
- [11. 动态空间划分与最近 K 个邻居](#neighbors)
- [12. 三维 ORCA 的几何意义](#orca)
- [13. 静态硬约束与速度优化器](#optimizer)
- [14. 整步扫掠与同步安全缩放](#safety)
- [15. 拥塞识别、优先级、退让与重规划](#traffic)
- [16. 积分、到达、提交与生命周期](#commit)
- [17. 用一个 agent 串起完整过程](#example)
- [18. 性能、内存与诊断口径](#performance)
- [19. 测试、边界和排查路线](#validation)
- [20. 源码阅读索引](#sources)

<a id="overview"></a>
## 1. 整个系统究竟在解决什么

### 1.1 不能把“走到目标”交给一个算法

想象一条鱼需要穿过几堵墙，途中还遇到迎面而来的鱼群。这里至少有四个不同问题：

| 问题 | 本项目的回答 | 输出 |
| --- | --- | --- |
| 球心在哪些地方可以存在、移动？ | 保守障碍代理、体素标签、BVH、扫掠查询 | 可行空间和合法路径边 |
| 从这里到目标，整体从哪里绕？ | 有预算的三维 A*，优先粗图、必要时细图 | 一串路径点 |
| 接下来这一小步往哪里、以多快的速度走？ | 路径跟随、交通退让、静态约束、ORCA | 候选速度 |
| 所有人同时走完这一步，整段轨迹安全吗？ | 独立连续碰撞检查、局部组同步缩放 | 最终可积分速度 |

A* 使用静态地图，不会把正在移动的其他 agent 烘焙进地图。ORCA 关注附近个体，也不会自行规划跨房间的长路线。交通恢复调整局部行为，必要时请求一条避开拥挤区域的新路线。

### 1.2 总流程

```mermaid
flowchart TD
    A[静态 AABB 障碍与体型上限] --> B[烘焙：膨胀、体素、连通域、BVH、粗图]
    B --> C[保存 bytes；运行时解码并缓存]
    C --> D[创建 World、搜索槽和 agent 初态]
    D --> E[读取所有 agent 在 t 时刻的状态]
    E --> F[请求调度、A*、平滑、跟随]
    F --> G[拥塞恢复调整期望速度与后续请求]
    E --> H[重建动态空间哈希、查询邻居]
    G --> I[静态硬平面与动态 ORCA 平面]
    H --> I
    I --> J[速度球内优化，得到候选速度]
    J --> K[静态扫掠、动态扫掠、局部组同步缩放]
    K --> L[积分到 nextPositions]
    L --> M[Complete、交换缓冲、Tick 加一]
    M --> E
    M --> N[指标观察与只读快照]
```

图中两条读取 t 状态的分支表达数据来源。**当前 World 的实际调度顺序仍是导航 → 邻居 → 避障 → 积分**，没有把导航与邻居查询安排成两个同时执行的独立任务。

### 1.3 3D 主线的模块组合

[Phase3ModuleFactory][factory] 创建以下组合，交给 [SimulationWorld][world] 持有：

| 接口 | 3D 实现 | 职责 |
| --- | --- | --- |
| `IScenarioInitializer` | `VolumeScenarioInitializer` | 一次性生成初始位置、目标、体型和速度 |
| `IPreferredVelocityProvider` | `VolumeNavigation` | 路径服务、跟随、拥塞恢复 |
| `INeighborSearch` | `SpatialHashNeighborSearch3D` 或 `BruteForceNeighborSearch` | 查询动态邻居 |
| `IAvoidanceSolver` | `VolumeAvoidanceSolver` | 约束构建、速度优化和整步安全层 |
| `IMotionIntegrator` | `VolumeEulerIntegrator` | 固定步长积分 |

这些接口在主线程上用于组织调度。真正进入 Burst 的 Job 是具体结构体，携带 Native 容器和数值参数，不把上述接口对象传入 Job。

3D 工厂只接受 `Full3D + None/ORCA + BruteForce/SpatialHash`。3D VO、RVO 和 KDTree 尚未实现，配置不支持时会抛错，不会自动换成二维算法。`None` 仍执行静态避障和静态扫掠，只关闭 agent 之间的 ORCA 与动态扫掠防护。

<a id="configuration"></a>
## 2. 参数与当前场景

### 2.1 配置分为三组

在 [SimulationProfile][profile] 中，3D 主线主要读取：

- `SimulationSettings`：时间步、后端、邻居范围、最近 K、ORCA 时间窗、动态哈希格尺寸。
- `ScenarioSettings`：种子、基础半径、最大速度、到达距离、个体差异、起终点分布。
- `VolumeSettings`：体素分辨率、体素尺寸、安全净空、搜索槽、搜索容量、每 Tick 预算、启发式权重。

`Profile.Navigation` 属于另一条导航实现；Full3D 要求其中的 `Enabled=false`。3D 的交通恢复也不读取那组二维交通参数。

### 2.2 Reef 资产中的实际参数

以下读取自 [ReefNavigation.asset][reefprofile] 和 [OceanReefLive.unity][reefscene]，不是照抄 `Default`：

| 参数 | 当前 Reef 值 | 含义 |
| --- | ---: | --- |
| 数量档位 | 128 / 1024 / 2048 | 场景 `AgentTier=2`，实际创建 2048 个 agent |
| 固定 dt | 约 1/30 s | 一秒仿真时间包含 30 步 |
| 每显示帧最多推进 | 2 Tick | 超出的追赶 Tick 记入掉 Tick 统计 |
| 细图 | 192³，0.5 m/格 | 世界边长 96 m，坐标范围为 −48 到 48 |
| 粗图 | 24³，4 m/格 | 每个轴缩小 8 倍，覆盖同一世界范围 |
| 障碍数 | 48 | 静态 AABB 代理 |
| 基础半径 | 0.65 m，±30% | 每个 agent 半径约在 0.455–0.845 m |
| 基础最大速度 | 5 m/s，±25% | 每个 agent 的上限约在 3.75–6.25 m/s |
| 到达距离 | 0.2 m | 球心到目标点的距离阈值 |
| 导航安全余量 | 0.08 m | 与最大体型一起决定地图净空 |
| 动态 ORCA 余量 | 0.08 m | 来自 `Simulation.Vo.SafetyMargin`，加到一对球半径和上 |
| 普通邻居范围 / K | 16 m / 48 | 范围内最多保留最近 48 个 |
| 普通动态哈希格边长 | 8 m | 来自 `Simulation.CellSize` |
| 动态 ORCA 时间窗 | 2 s | 预测相对速度的时间范围 |
| 搜索槽 / 每槽容量 | 2 / 262144 节点 | 两份可以跨 Tick 延续的搜索工作区 |
| 每 Tick 搜索扩展预算 | 4096 | 全部槽共享的节点弹出次数预算 |
| 每 Tick 搜索完成预算 | 16 | 搜索循环中结束的请求数量上限 |
| 启发式权重 | 1.5 | 启用当前加权粗图路线 |
| 侧向偏置 | 0.03 | 给路径跟随方向一个小的确定性偏移 |
| 随机种子 | 7 | 复现实验初态 |

Profile 文件中的 `Simulation.AgentCount=16` 会在 Bootstrap 创建世界前被所选档位覆盖，因此它不是该场景的实际运行数量。

注意这里有三个不同的“格子尺寸”：**0.5 m 细导航体素、4 m 粗导航体素、8 m 动态邻居桶**。安全扫掠还会按当前体型和速度计算第四种桶尺寸。它们服务不同问题，不能互相替换。

### 2.3 地图净空为什么使用最大体型

源码中的关系是：

```text
Scenario.VolumeClearanceRadius = 基础 Radius × (1 + VolumeSizeVariation)
地图 ClearanceRadius = VolumeClearanceRadius + Volume.SafetyMargin
Reef：0.65 × 1.3 + 0.08 = 0.925 m
```

所有 agent 共用这一张按最大体型保守处理的静态地图。所以小球也不能使用只有小球能通过的窄缝。这样省去了多种体型地图和按半径判边的复杂度，代价是对小球偏保守。

静态几何查询沿用这份统一净空；动态 ORCA 和球体扫掠则使用一对 agent 各自的实际半径。

<a id="buffers"></a>
## 3. 数据组织、所有权和双缓冲

### 3.1 SoA：把同类字段放在连续数组中

[AgentStorage][storage] 没有为每个 agent 创建一套行为组件，而是用持久 NativeArray 存储：

```text
ids              [id0, id1, id2, ...]
positions        [p0,  p1,  p2,  ...]
velocities       [v0,  v1,  v2,  ...]
goals            [g0,  g1,  g2,  ...]
parameters       [Radius, MaxSpeed, ArrivalDistance] × N
preferred        [期望速度] × N
nextVelocities   [最终速度输出] × N
nextPositions    [积分位置输出] × N
status           [SolveStatus] × N
```

这叫 SoA，按字段组织数组。积分只需要位置和最终速度；邻居查询主要读取位置；求解器还读取半径和速度。连续数据适合顺序访问，也方便每个并行任务只写自己的索引或切片。

`AgentReadView` 是这些数组的只读视图，`MotionOutput` 借出速度和状态输出数组，初始化视图只在启动阶段用于填充初态。**视图不是一份数据副本，也没有内存所有权。**

### 3.2 为什么必须双缓冲

假设两个球在同一条走廊上迎面运动。如果直接按数组顺序执行“计算 A、移动 A、计算 B、移动 B”：

- A 看到的是 A(t)、B(t)。
- B 看到的却是 A(t+dt)、B(t)。

两者没有在同一个世界状态上做决定；改变遍历顺序就可能改变结果。并行时还会发生读写冲突。

本项目的做法是：

```text
整个 Tick 的输入：positions(t)、velocities(t)
                         │ 所有 agent 都读这一份
                         ▼
期望速度 → 邻居 → 求解 → nextVelocities
                         ▼
nextPositions = positions(t) + nextVelocities × dt
                         ▼
等待全部工作结束，然后统一交换当前与下一步数组
```

例如 A、B 在 x=−1、+1，dt=0.1 s，最终速度为 +1、−1 m/s：积分分别写出 −0.9、+0.9；直到两者都完成，当前状态才整体切换为这组值。

### 3.3 Commit 交换引用，不复制 N 个位置

`AgentStorage.Commit()` 的核心相当于：

```csharp
Swap(ref positions, ref nextPositions);
Swap(ref velocities, ref nextVelocities);
```

交换的是 NativeArray 句柄。两次交换本身是常数成本，实际求解与积分仍然是逐 agent 工作。

只有位置和速度是这组双缓冲。ID、目标和参数没有第二份；`preferred`、`status` 也是单份阶段数据。输出约定要求每一步覆盖全部活动索引，避免读到旧值。

### 3.4 上一 Tick、当前快照和调试数据

提交后，原来的当前位置/速度落到了 `nextPositions/nextVelocities` 句柄中。`AgentStorage.Previous` 借此提供上一步输入。

- `World.Snapshot`：已经提交的最新位置和速度。
- `World.DebugSnapshot.Inputs`：产生上一步邻居、期望速度和求解结果时的输入位置和速度。

如果 Tick 已经从 100 变成 101，调试约束对应的是输入 Tick 100。把 Tick 101 的位置和 Tick 100 的约束拼在一起，会错误解释避障行为。

外部消费者也不能长期保留 `Snapshot` 的 NativeArray 视图：后续数组会被交换、覆盖或释放。要跨 Tick 保存历史，需要复制到自己拥有的存储。

### 3.5 ID、数组索引和所有权

邻居缓冲里存的是 **agent 数组索引**，不是稳定 ID。稳定 ID 用于身份识别、距离相同时的排序和 ORCA 对称退化处理。当前初态恰好 `Id=i`，接口本身没有要求两者永远相等。

| 数据 | 持有者 | 释放方式 |
| --- | --- | --- |
| agent 状态和邻居结果 | `SimulationWorld` | World Dispose |
| 解码后的细图、粗图和托管地标表 | `BakedNavigationVolume` 缓存的 `NavigationVolume` | 托管对象生命周期；多个 World 可共享 |
| 搜索槽、Native BVH、Native 地标表 | `VolumeNavigation` | 模块 Dispose；先释放借用者再释放共享表 |
| 每个 agent 的路径数组 | `VolumeNavigation` | 向 `ArrayPool<float3>` 借用，换容量/释放时归还 |
| 平面、候选速度、安全桶等 | `VolumeAvoidanceSolver` | 求解器 Dispose |
| 普通动态空间哈希桶 | `SpatialHashNeighborSearch3D` | 查询模块 Dispose |

<a id="tick"></a>
## 4. 启动、固定时钟与一次 Tick

### 4.1 场景启动发生了什么

[VolumeSimulationBootstrap][bootstrap] 的 `Start()` 调用 `ResetSimulation()`：

1. 释放旧 World，清空外部展示状态，重置时钟和指标，增加 `Generation`。
2. 校验 Profile，复制 `SimulationSettings` 值，应用数量档位及运行时后端/查询/算法选择。
3. 从 `BakedNavigationVolume.Load()` 取得共享地图；必要时解码。
4. 工厂验证维度、算法、地图分辨率、体素尺寸和净空是否匹配。
5. 创建导航、邻居、避障和积分模块；导航在需要时准备粗图地标表。
6. World 分配 agent/邻居缓冲，调用初始化器，检查初态。
7. 创建运行指标，发布 Tick 0 快照。

运行时设置是值快照。直接改 Profile 的字段不会自动修改正在运行的 World，Reset 才会重新读取。

### 4.2 起点和目标怎样生成

`VolumeScenarioInitializer` 使用种子驱动采样。位置和目标都落在最大连通域的体素中心上；每次寻找位置最多尝试 16384 次，失败会明确抛错。

Reef 的 `DistributedRooms` 把空间按水平 3×3、上下两层分成 18 个起终点区域：

```text
startRoom = i % 18
goalRoom  = (startRoom + 1 + (i / 18) % 17) % 18
```

这让起点均匀覆盖各区域，目标循环指向其他区域。初始化器在区域中心附近采样，再吸附到自由体素中心。起点之间、目标之间分别满足 `ri + rj + 0.3 m` 的间隔；不是要求每个起点与全部目标也保持该间隔。

体型和速度来自 `(seed, agent index)` 派生的独立随机流，不消耗起终点采样流。切换数量档时，前面已有 agent 的体型、速度、起点和目标保持稳定，便于对照。

初态检查包括唯一 ID、有限数值、正半径和正速度上限、初速度不超限，以及 Full3D 初始球体不重叠。初始化中的全局间距检查和 World 的初态验证都可能有 O(N²) 工作；它们属于启动成本。

### 4.3 固定时间步与追赶上限

[FixedStepClock][clock] 使用累加器：

```text
accumulator += 本帧经过的真实时间
due = floor(accumulator / dt)
执行次数 = min(due, MaxStepsPerFrame)
accumulator -= due × dt
DroppedTicks += due - 执行次数
```

超额部分被丢弃，保留不足一个 dt 的余数。比如 dt≈33.3 ms，一帧经过 200 ms，本应推进约 6 步，上限为 2 时执行 2 步、记录掉 4 步。

**掉 Tick 不会把下一步的 dt 放大。** 这保持碰撞和速度计算的固定步长，但仿真时间会落后墙钟。无限追赶会让慢帧积累更多仿真工作，进一步拖慢下一帧，因此这里限制追赶。

Bootstrap 使用 `Time.unscaledDeltaTime` 驱动自己的时钟；它没有依赖 Unity 的 `FixedUpdate()` 来逐步推进 World。暂停和单步也是由 Bootstrap 管理。

### 4.4 一次 World.Step 的准确顺序

```text
Ready
  → ScheduleStep()
      创建 StepContext(Tick, settings)
      PreferredVelocity.Schedule：导航、跟随、交通恢复
      Neighbors.Schedule：建立动态索引、查询最近 K
      Avoidance.Schedule：平面求解与整步安全层
      Integrator.Schedule：写 nextPositions
  → CompleteStep()
      pending.Complete()
      agents.Commit()
      Tick++，保存计时和主线程分配量
  → Ready
```

`StepContext.Tick` 表示输入状态的 Tick。一次 Step 结束后 World.Tick 增加 1，所以请求的零起始 `ReadyTick` 和调用 Step 的次数可能相差 1。

World 使用 `Ready / Scheduled / Faulted / Disposed` 状态机。未提交时不能读取 `Snapshot` 或再 Schedule，一次提交也不能重复执行。释放前先完成仍持有 Native 内存的 Job。

`Schedule()` 不等于整个过程完全异步：导航内部的 A* 片段、路径跟随以及避障中的安全 Job 会显式 Complete。当前结构使用 Jobs/Burst 加速数值工作，也保留同步点来维护调度和安全数据。

`MeasureStages=true` 时，World 还会在每阶段后 Complete，以测量实际执行和等待时间。关闭时，不会为了阶段计时额外添加这些屏障，但模块内部原有的 Complete 仍然存在。

<a id="bake"></a>
## 5. 静态地图的离线预处理

### 5.1 输入是障碍代理，不是运行时逐三角形碰撞

[VolumeBake.Bake()][bake] 接收一组 `VolumeBox`，每个盒子用 `Min/Max` 表示一个轴对齐包围盒 AABB。

Reef 的障碍结构来自 [ReefRouteLayout][layout]，再由 [OceanReefBuilder][reefbuilder] 把代理传给烘焙。布局包括分隔墙、通口中的挡板、岛体和海床，共 48 个盒子；12 个连接位置各有上下两个通口，此外保留外围和越顶绕行空间。

“18 个区域”用于组织起终点和描述空间，并不是路径服务中的 18 节点房间图。当前路径服务实际搜索的仍是粗、细体素图，也没有运行一个独立的通口预约系统。

### 5.2 第一步：障碍向体素面外侧对齐

设世界原点为 `origin`，体素边长为 `s`：

```text
snappedMin = origin + floor((sourceMin - origin) / s) × s
snappedMax = origin + ceil ((sourceMax - origin) / s) × s
```

最小面向外取 floor，最大面向外取 ceil。因此一个比体素还薄的墙也不会因为没有覆盖任何体素中心而消失。

这是保守近似：盒子可能略变大，但不会向内缩小。粗图使用更大的格子重新外扩，所以会比细图封住更多窄通道。

### 5.3 第二步：把有限大小球体转成点的可行空间

球心不能离实体过近。项目把每个盒子在 XYZ 方向各扩张 `r=最大半径+导航余量`，世界边界则向内收缩 r。之后就可以查询“球心这条线段是否穿过扩张后的盒子”。

```text
原盒子 [Min, Max]
球心禁入范围 [Min - r, Max + r]
世界球心范围 (WorldMin + r, WorldMax - r)
```

这里逐轴扩张产生的是一个更大的盒子。精确的球与盒子 Minkowski 和在角落处是圆角形状；当前盒状扩张包含它，因此角落判断偏保守。

不要把“体素中心标为自由”理解为整个体素立方体都自由。路径边、平滑和运动仍会检查连续线段，不能只靠端点标签。

### 5.4 第三步：生成体素标签

每个体素只常驻一个 int 标签：

| 值 | 含义 |
| --- | --- |
| `-1` | 被扩张障碍或边界阻挡 |
| 正整数 | 自由格所属的连通域 |
| `0` | 烘焙过程中的未访问自由格；完成后不应残留 |

一维索引采用：

```text
index = (z × Resolution + y) × Resolution + x
center = WorldMin + (int3(x,y,z) + 0.5) × CellSize
```

Reef 细图有 192³=7,077,888 个体素，常驻标签约 27 MiB。它没有为每个自由体素创建 C# 节点对象，也没有为细图常驻保存全部 26 条边。

### 5.5 第四步：计算与合法移动一致的连通域

连通域用于快速回答“起点和目标是否根本不相通”。烘焙先用六个轴向邻居做队列洪泛，再检查可能跨分量连接的合法对角线，并用并查集合并。

为什么不能到六邻接就结束？运行时 A* 支持 26 个方向；只看六邻接得到的连通域，可能错误地把一条合法对角通路判为断开。

对角合并不会仅凭两个格子都自由就放行，而是调用 `SegmentClear(centerA, centerB)`。障碍角落不能被对角线穿过。合并完成后统计各连通域大小，记录 `LargestComponent` 和 `FreeCells`。

### 5.6 第五步：构建粗图

满足 `Resolution >= 64` 且可被 8 整除时，烘焙递归创建更低分辨率图：

```text
coarseResolution = fineResolution / 8
coarseCellSize   = fineCellSize × 8
```

物理范围、球体净空不变，障碍重新按粗格子面向外对齐。Reef 的 192³→24³，格数减少到 1/512。

粗图内部边合法意味着在细图中也保守可行；粗图不通则不能推出细图不通，因为粗外扩可能封掉真实窄路。如果粗烘焙完全没有自由空间，保留细图继续工作。

### 5.7 保存与加载

`VolumeBake.Encode()` 保存：魔数、格式版本、尺寸、净空、原点、连通域统计、盒子、BVH、RLE 标签，以及递归编码的粗图。载荷末尾附 SHA-256 校验。

RLE 把连续相同标签压成“长度+标签”，减少文件尺寸。解码后仍恢复完整 int 数组，**磁盘压缩不等于运行时标签也以压缩形式查询**。

`Decode()` 校验摘要、格式、分辨率、体素尺寸、净空、数组数量和标签游程，再恢复地图，不重新生成障碍或做连通性计算。

`BakedNavigationVolume.Load()` 会缓存解码后的地图。Reset 可复用这份静态地图，世界自己的 Native 工作区仍需重建。

另一个容易混淆的字段是 `NavigationVolume.Version`：当前返回 `VolumeBake.FormatVersion`，即格式版本 2。它不是每次修改障碍都会自动递增的地图内容版本，不能当成运行时热更新地图的完整失效机制。

### 5.8 哪些预处理其实发生在第一次加载后的世界初始化

静态地图和粗图通过 bytes 离线保存；**ALT 地标距离表没有写进这份 bytes**。

当 `UseCoarseRoutes=true`、`HeuristicWeight>1` 且有粗图时，`VolumeNavigation` 调用 `PrepareLandmarks()`。第一次为该地图构建地标表，之后由地图缓存。Jobs 世界再复制一份只读 Native 表供所有槽共享。

所以必须分清：离线 Bake、运行时 Decode、首次地标构建、每个 World 的工作区初始化，是四项不同成本。

<a id="bvh"></a>
## 6. BVH 与连续静态几何查询

### 6.1 为什么已经有体素，还要 BVH

体素告诉我们图节点是否可用、属于哪个连通域。很多热路径还需要问：“从任意世界坐标 a 到 b 这整段是否安全？”

例如端点连接、跳过路径点、带侧偏的前方运动、某个退让目标、最终一步运动，都不是简单的单个标签查询。逐个遍历全部障碍可行，但障碍多时重复成本高，因此使用 BVH 加速。

### 6.2 树怎样构建与扁平存储

[VolumeGeometry.Build()][geometry] 对盒子集合求总包围盒，在最长轴上按盒子中心排序，一分为二递归构建。叶子对应一个障碍，内部节点对应一组障碍的包围盒。

树最终按深度优先顺序放在连续数组中，每个节点有：

- `Min/Max`：节点包围盒。
- `Obstacle`：叶子障碍索引，内部节点为 −1。
- `Escape`：整棵子树之后的数组位置。

查询时若线段与该节点不相交，就 `node=Escape`；相交才进入后续子节点。这样无需递归调用或临时栈，适合 NativeArray 和 Burst。

### 6.3 线段与盒子的 slab 检查

把线段写为 `p(t)=a+t(b-a)`，t∈[0,1]。对每个轴求进入、离开盒子区间的 t，最后取三轴区间的交集。

```text
enter = max(各轴进入时间, 0)
exit  = min(各轴离开时间, 1)
enter > exit：不相交
否则：相交，首次接触发生在 enter
```

某一轴方向接近零时，直接检查起点是否位于该轴范围内，避免除以接近零的数。盒子在查询时按净空扩张，边界按净空收缩。

### 6.4 三种常用查询

| 查询 | 用途 |
| --- | --- |
| `NavigationVolume.SegmentClear(a,b)` | 托管侧完整线段合法性 |
| `VolumeQuery.SegmentClear(a,b)` | Job 使用 Native BVH 做同类检查 |
| `VolumeQuery.SafeFraction(a,b)` | 求运动到首次接触之前可走的比例 |

`SafeFraction` 从边界和障碍中取最早接触比例；接触时还退回约 0.0001 m 的世界空间间隔。没有碰撞时返回 1，起点已经非法时返回 0。

`NavigationVolume.Clearance()` 则是另一种查询：遍历源盒子求保守 L∞ 净空，并不是体素距离场，也不是 BVH 的整段查询。项目没有常驻一个完整三维 SDF。

<a id="requests"></a>
## 7. 路径请求和预算调度

### 7.1 每个 agent 有路径记录，搜索工作区由少数槽共享

[VolumeNavigation][navigation] 为每个 agent 保存：`AgentId`、`RequestId`、目标、请求/就绪 Tick、状态、路径点数量和游标。

完整搜索工作区只创建 `min(agentCount, SearchSlots)` 份。2048 个 agent 不会拥有 2048 份 A* 节点池。当前两个搜索槽跨 Tick 延续未完成搜索，空闲后接收队列中的下一个请求。

这里的“两个槽”是两份可暂停恢复的状态。当前 `BurstVolumePathfinder.Advance()` 会 Schedule 后立刻 Complete，因此不代表有两个 A* 同时在两个线程里长期运行。

### 7.2 哪些情况触发请求

每一步导航首先扫描 agent：

- 从未请求过路径。
- 目标改变；同时清除该 agent 的拥堵惩罚和交通恢复状态。
- 已标为 Arrived，却又被避让行为带离目标距离。
- 路径跟随发现当前连接段失效，达到重试时间后安排重请求。
- 长时间拥堵，交通恢复要求绕行。

重新请求会撤销该 agent 占用的活动搜索槽。FIFO 环形队列用 `queued[]` 避免同一 agent 重复排队；旧队列项出队时还会检查当前路径状态，避免提交过期工作。

### 7.3 先检查能否直达

`Request()` 首先尝试 `Map.SegmentClear(position, goal)`。没有生效中的拥堵惩罚且整段可通时，直接存 `[当前位置, 目标]`，立即 Ready，不进入 A*。

这通常比跑一次“最终发现能直走”的搜索更便宜。初次 Ready Tick 也会记录，供“首路径等待”统计。

但它带来一个预算细节：**4096 扩展和 16 完成请求限制的是后面的搜索循环，不限制前面整个 N-agent 直达扫描**。大量直达请求可能在同一 Tick 就绪。

### 7.4 两层预算和轮转片段

搜索循环同时受两个条件限制：

```text
LastExpandedNodes < ExpansionsPerTick
completed < RequestsPerTick
```

每轮轮转一个槽，最多调用 `Advance(min(256, 剩余扩展预算))`。一个大请求不会独占全部片段；未结束就保存堆、节点和 g 值，下次接着搜索。

“扩展一个节点”在这里指从堆弹出并处理一次，可能继续检测 26 个方向。因此 4096 节点不是 4096 次距离运算，更不是一个硬性的毫秒上限。端点查询、路径平滑、队列维护、跟随和交通恢复也不计入扩展次数。

### 7.5 状态必须明确区分

| `VolumePathStatus` | 实际含义 | 后续处理 |
| --- | --- | --- |
| `Pending` | 排队或预算用完，搜索尚未结束 | 后续 Tick 继续 |
| `Ready` | 有可用路径 | 跟随 |
| `Arrived` | 导航阶段判断已进入目标距离 | 期望速度通常为零，仍参与避让 |
| `NoPath` | 图连通域不符或搜索耗尽 OPEN | 静态图不变时不盲目反复搜索 |
| `InvalidEndpoint` | 无法找到合法端点锚点 | 每 Tick 最多处理 4 个这类重试；一次重试后设 2 s 间隔 |
| `CapacityExceeded` | 搜索节点工作区不足 | 不能据此声称地图无路；需要调整容量、目标或重置 |

搜索耗时未结束是 Pending，内存容量耗尽是 CapacityExceeded，两者都不能伪装成 NoPath。

<a id="astar"></a>
## 8. A* 的图、堆和搜索状态

### 8.1 节点与边

节点是自由体素的中心，邻居偏移为 `(dx,dy,dz)∈{-1,0,1}³`，排除全零，共 26 个方向。

每条边要满足世界范围、自由中心和连续静态净空。Reference 通过 `map.Edge()`；Burst 通过 Native BVH 的 `SegmentClear()` 检查边的两个中心和整段。不能仅凭对角终点自由就穿过障碍角落。

基础边长为：

```text
轴向：s
面对角：√2 × s
体对角：√3 × s
有拥堵惩罚且边穿过惩罚球：上述长度 × 9
```

### 8.2 任意位置怎样连接到图

真实位置和目标不一定在格子中心。`NavigationVolume.Anchor()` 检查所在格及周围 3×3×3 个格子，在自由且有合法连接段的候选中选择最近中心。

这不是在整个地图搜索最近自由点：局部找不到就返回 InvalidEndpoint。开始搜索前还比较两个锚点的连通域，明显断连时无需探索大量节点。

### 8.3 g、h、f 与稀疏工作区

```text
g(n)：从起点锚点走到 n 的已知最小图成本
h(n)：从 n 到目标锚点的静态距离下界
f(n)=g(n)+weight×h(n)
```

每个已发现节点只保存 `Cell / Parent / Heap / G / F`。通过“体素索引→工作区节点索引”的字典或 `NativeParallelHashMap` 查找节点。

细图可能有数百万格子，但一次请求通常只探索其中一部分。使用容量受限的稀疏节点池，就不需要为每槽分配整张细图大小的 g、父节点和访问标记数组。

### 8.4 OPEN 使用二叉最小堆

OPEN 中优先比较 f；f 相同偏向较大的 g，再相同按体素索引排序。固定规则减少相同输入下的不必要顺序差异。

- `Pop()`：取最小元素，末尾元素补根并向下调整。
- 新节点：插入末尾并向上调整。
- 已有节点发现更小 g：更新父节点、g、f，再向上调整。
- 已弹出节点又发现更小 g：重新加入 OPEN。

最后一点很关键：加权或不一致启发式下，不能假设弹出过的节点永远不需要更新。实现支持以更优 g 重新打开节点。

堆的插入/弹出大体为 O(log V)，V 是当前发现的节点数。每次扩展最多检查 26 条边，几何查询和启发式计算也是实际成本的一部分。

### 8.5 找到目标后如何回溯

节点的 Parent 指向上一个工作区节点。目标出堆后，沿 Parent 反向走到起点，再反转为前进顺序：

```text
真实 start → 起点中心 → 中间中心… → 目标中心 → 真实 goal
```

`CopyPath()` 之后还会平滑。一般搜索时 `GraphCost` 是锚点之间累计的图边成本，不包含两个真实端点连接段；直达快捷结果则记录真实直线长度。它不能不加区分地当作最终平滑路线或实际运动的总长度。

<a id="optimization"></a>
## 9. 分层、启发式、缓存与 Burst 优化

### 9.1 第一层优化：先搜索更小的保守图

当前运行逻辑启用粗图的实际条件是：

```text
UseCoarseRoutes && HeuristicWeight > 1 && Map.Coarse != null
```

因此将权重设为 1，会使 `VolumeNavigation` 的常规请求走细图精确 A*；不是只改堆里 h 的倍数。

粗搜索成功后直接把粗路线平滑为世界坐标路径，**没有再对每条粗边运行一遍细图 A***。细图负责真实端点连接和平滑的连续几何检查。

粗图任意终结失败，包括断连、端点失败、容量失败，都先重新开始细图搜索。只有粗搜索还处于 Pending 时继续等待，不因单次预算耗尽立即回退。

### 9.2 粗图端点为什么要借用细图几何

有时真实位置在细图中合法，但落在粗图向外扩大的障碍区域里。如果粗 Anchor 连真实端点也用粗实体检查，会直接拒绝一条本来可连接的路线。

所以粗搜索传入 `endpointMap=Map`：

- 候选锚点仍必须是粗图自由格。
- 真实端点到该粗中心的连接段用细图检查。
- 粗图内部边仍使用粗图几何。
- 路径平滑用细图检查。

这保留了粗图加速，同时允许合法端点安全地跨过粗外扩产生的多余禁区。

### 9.3 第二层优化：三维 26 邻接的精确无障碍距离

设三个坐标差的绝对值排序后为 `a≤b≤c`，暂时以格数为单位。在无障碍情况下：

1. 走 a 次体对角，三个轴一起减少。
2. 再走 b−a 次面对角。
3. 最后走 c−b 次轴向。

因此：

```text
hGrid = [a√3 + (b-a)√2 + (c-b)] × s
      = [c + (√2-1)b + (√3-√2)a] × s
```

例如差值为 (2,3,5)，无障碍图距离是 `2√3+√2+2≈6.878` 格。欧氏直线长度约 6.164 格，更小但较弱；曼哈顿距离为 10 格，超过该图实际最短成本，不能作为这里的可采纳下界。

障碍只会让路线更长，非负拥堵惩罚也只会增加成本，所以 hGrid 对这些图仍然是下界。

### 9.4 第三层优化：ALT 地标下界

仅凭坐标差不知道墙在哪里。两点隔墙很近，真正路线可能必须绕到远处通口。`VolumeLandmarks` 在小型粗图上选 4 个地标，从每个地标运行一次静态 Dijkstra，保存到各节点的图距离。

无向图的三角不等式给出：

```text
d(n,g) ≥ |d(L,n) - d(L,g)|
hALT(n,g) = max over landmarks L of |d(L,n)-d(L,g)|
h(n) = max(hGrid(n,g), hALT(n,g))
```

例如某个地标到 n 的图距离为 10 m，到目标为 70 m，那么 n 到目标至少要 60 m。即使两者直线只差 8 m，这个地标仍能提供绕墙信息。

实现还有三处限制：

- 地标按最大连通域中的最远点采样展开，其他分量没有有限距离时忽略该下界。
- 为控制浮点相减误差，实际 Bound 再减去 `0.001×max(d1,d2)` 并截到非负。
- 粗图的距离不能拿来作为细图下界；粗障碍更保守，距离可能高估细图路线。细图回退停止使用粗地标表。

当前非负拥堵惩罚不用重建静态地标表，因为静态最短距离仍不超过增加惩罚后的最短距离。

### 9.5 加权 A* 的取舍

当前权重为 1.5，让搜索更偏向目标，通常减少扩展；它不保证输出原始静态图的最短路线，更不保证最短行驶时间。

权重为 1、无容量失败、搜索完成时，可对所搜索图的最短成本做精确对照。随后启用直达和平滑，输出变成世界坐标折线；再加动态避让，实际行程会继续改变。不能把这些不同意义的“最短”混在一起。

### 9.6 第四层优化：缓存粗图的合法边

`BurstVolumePathfinder` 为每个粗格常驻一个 uint：27 个偏移槽中跳过中心，位标记各方向是否合法，最高位表示该格已经初始化。

第一次扩展某粗格时做完整 BVH 检查，之后跨请求复用。缓存只保存静态边合法性；**穿拥堵球的 9 倍成本每次重新计算**，不会因复用缓存丢失动态惩罚。

细图不保存全量边缓存，避免数百万格子额外常驻数据。每个搜索槽有自己的粗边缓存；地标预处理使用的临时边表则在构建后释放，二者不是同一个数组。

### 9.7 第五层优化：把有界扩展内核放进 Burst

[VolumePathfinder][pathfinder] 是托管 Reference 实现；[BurstVolumePathfinder][burstpathfinder] 用持久 NativeArray、NativeParallelHashMap 和具体 `IJob` 执行扩展、堆与稀疏索引。

它没有把整个导航服务搬进一个 Job：Begin 中的端点检查、请求队列、完整路径复制和平滑仍在托管侧。`Advance(budget)` 调度一个扩展片段并等待完成，再把结果交回调度器。

Burst 版本也没有为每槽复制整张 192³/256³ 标签图。端点由托管地图检查，扩展边使用体积较小的 Native BVH。原生地标距离表则每个 World 一份，各槽只读借用。

这些优化解决的层次不同：粗图减少搜索空间，启发式减少无效扩展，边缓存减少每次扩展的几何成本，Burst 降低内核执行成本，预算把剩余工作分摊到多个 Tick。

<a id="following"></a>
## 10. 路径平滑与路径跟随

### 10.1 平滑是有碰撞检查的折线简化

`CopyPath()` 先回溯完整路径，再尝试从最近保留点直接连接更远点。连接段不穿静态障碍、也不穿当前拥堵惩罚球时，可以省去中间点；一旦失败就保留前一个点。

它没有拟合贝塞尔曲线或样条。输出仍是分段直线，每条被采用的跳跃段都要经过几何检查。惩罚区是软代价区域，但平滑不能随意把绕行路线重新拉直穿过去。

### 10.2 只把当前需要的一小段路径传给 Job

每个 agent 的完整路径保存在池化 `float3[]` 中。每 Tick 从 `Cursor` 开始，最多复制 5 个点到固定 Native 工作缓冲。

这样跟随 Job 不必读取托管变长数组，也不用每次把所有完整路径送入 Native 容器。5 是实现中的局部前视上限，不是整条路线只能有 5 个点。

### 10.3 FollowJob 的顺序

对每个 agent：

1. 先把期望速度设为零；若已在到达距离内，返回 Arrived 标记。
2. 没有 Ready 路径点时保持零，等待路径服务。
3. 检查当前位置到第一个待跟随点的线段；不通就返回重请求标记。
4. 距当前路径点小于 `Radius×0.25` 且下一段可通时推进。
5. 从这批最多 5 个点的最远处向前试，能直连且不穿惩罚区就跳过中间点。
6. 朝所选点生成速度，并返回游标推进量。

游标是对完整路径的进度索引。局部前视能省掉更多折点，也能在避障带偏后重新接入路线。

### 10.4 期望速度如何计算

设 `delta=target-position`、`L=length(delta)`、`d=normalize(delta)`：

```text
速度大小 = min(MaxSpeed, L/dt)
偏置强度 = PreferredSideBias × min(1, L/(4×Radius))
方向 = normalize(d + 偏置强度 × Side(d))
Preferred = 方向 × 速度大小
```

`L/dt` 防止一步跨过局部目标；不是带加速度的减速模型。靠近路径点时侧偏逐渐减弱，避免临近目标仍绕圈。

`Side(d)` 用一个与 d 不接近平行的参考轴，在 d 的法平面中构造确定性方向。三维里它不一定是世界水平面的左或右，也可能带竖直分量。

带偏方向还要检查一段最多约 0.5 s 的前方运动。如果它撞静态障碍，就退回原始朝路径点的方向。

最终这只是 Preferred。后续退让可能替换它，ORCA 可能旋转或减小它，安全层还可能继续缩放。因此“路径已 Ready”不代表这一 Tick 一定有位移。

<a id="neighbors"></a>
## 11. 动态空间划分与最近 K 个邻居

### 11.1 三类空间结构分别处理什么

| 结构 | 放什么 | 什么时候变化 | 回答什么 |
| --- | --- | --- | --- |
| 细/粗导航体素 | 静态可行位置与连通域 | 重烘焙时 | 长路线能从哪里走 |
| 障碍 BVH | 静态障碍 AABB | 重烘焙时；World 拷贝为 Native | 一条线段是否撞环境 |
| 动态空间哈希 | 当前 agent 球心 | 每 Tick 重建 | 附近有哪些运动个体 |

当前没有三维八叉树，也没有三维 KDTree。空间哈希使用 `int3` 单元坐标作为 key，一个桶可以保存多个 agent 索引。

### 11.2 每 Tick 重建哈希

[SpatialHashNeighborSearch3D][hash] 的 BuildJob 先 Clear 持久桶，再把所有 agent 插入：

```text
cell = floor(position / Simulation.CellSize)
buckets.Add(cell, agentIndex)
```

负坐标必须 floor。例如格边长 8 m 时，x=−1 属于格 −1，不能用向零截断把它塞进格 0。

当前构建是一个 `IJob` 顺序插入，随后查询是 `IJobParallelFor`。桶容器长期复用，每步更新内容；并没有每 Tick 新建全部哈希对象，也没有实现增量迁桶。

### 11.3 查询范围覆盖哪些桶

对于位置 p 和查询半径 R：

```text
low  = floor((p-R)/cellSize)
high = floor((p+R)/cellSize)
```

遍历这个格坐标盒，再计算 p 到每个桶 AABB 最近点的平方距离。如果该距离大于 R²，整个桶跳过；否则枚举桶中 agent，再做真实 XYZ 球形范围判断。

若格坐标盒的桶数大于 `agentCount×8`，实现直接回退遍历全部 agent，避免花大量时间枚举空桶。该回退仍做同样的最近 K 选择。

### 11.4 结果不仅是“桶里所有人”

[NearestNeighbors.Insert()][brute] 负责共同的筛选规则：

1. 排除自己。
2. 排除 XYZ 距离超出范围者。
3. 按 `(distanceSquared, stable ID)` 从小到大插入。
4. 最多保留 K 个，记录范围内被丢弃的数量。

它用固定切片内的插入排序，K 较小时实现简单；每个候选最坏可能移动 O(K) 项，并不是每个候选严格 O(1)。

`NeighborBuffers` 采用 `N×K` 扁平布局：agent i 的第 k 个邻居位于 `i*K+k`。`Counts[i]` 决定有效长度，旧的无效尾部无需每步全清零。

### 11.5 必须观察的三个统计量

- `CandidateCounts`：进入候选枚举的数量，尚不等于全部在半径内。
- `DroppedCounts`：半径内存在、但被 K 上限挤掉的数量。
- `BucketOccupancy`：自己所在桶的人数，包含自己。

哈希格太大，单桶人多；太小，查找桶数量多。搜索半径和 K 也会增加求解工作。当前 8 m 格、16 m 范围、K=48 是该场景的选择，不是通用最佳值。

哈希在分布均匀、局部候选有界时能显著减少全 pair 工作；所有球挤在少数桶时仍可能接近 O(N²) 候选枚举。它改善典型情况，不改变最坏情况下密集邻域的事实。

普通 K 邻居是 ORCA 预测层的输入。最终安全层使用另一套范围更短、没有 K 截断的检查，下一节之后会详细说明。

<a id="orca"></a>
## 12. 三维 ORCA 的几何意义

### 12.1 从球体相撞转为相对速度问题

对球 A、B 定义：

```text
p = positionB - positionA
v = velocityA - velocityB
R = radiusA + radiusB + 动态 ORCA 安全余量
```

若双方保持速度，相对位置变为 `p-v×t`。在时间窗 τ 内存在某个 t，使该向量长度小于 R，就会进入碰撞范围。

在相对速度空间中，把所有这样的 v 收集起来，形成有限时间窗的速度障碍：可以理解为带球面截帽的圆锥区域。

这里操作的是“速度空间中的点和面”。它不是在世界空间造一个实体墙，也不是对当前位置施加物理弹簧力。

### 12.2 需要多大速度修正

[OrcaGeometry3D.Build()][orcageometry] 分情况求当前相对速度到安全边界的修正 `u` 和单位法线 n：

| 情况 | 几何处理 |
| --- | --- |
| 两球分离，最近投影落在有限时间窗截帽 | 以 `p/τ` 为中心的速度球面构造修正 |
| 两球分离，投影落在圆锥侧面 | 沿相对速度与圆锥的几何关系求修正 |
| 已进入扩张半径范围 | 用 dt 取代 τ，要求更快分离 |

即使真实球未重叠，也可能已进入加了 ORCA 余量的范围，此时会进入第三种分支。

当两球正对着沿圆锥轴运动，可能有无穷多个对称侧向法线。实现用稳定 ID 和 `Side(axis)` 选定一组互反法线，避免除零、NaN 或双方选到不一致的退化方向。

### 12.3 一对球生成一个速度半空间

分给 A 的修正比例为 share，平面通过 `velocityA + share*u`：

```text
dot(n, chosenVelocityA) ≥ dot(n, velocityA + share×u)
```

项目统一把约束表示为：

```text
dot(Normal, velocity) ≥ Offset
```

多个邻居产生多个半空间，与 `|velocity|≤MaxSpeed` 的速度球相交。求解目标是尽量接近期望速度。

默认平等责任时 share=0.5，双方各承担一半相对修正。当前系统还允许交通优先级调整责任：

```text
shareA = priorityB / (priorityA + priorityB)
shareB = priorityA / (priorityA + priorityB)
```

例如 A 优先级 5、B 优先级 1，则 A 承担约 1/6、B 承担约 5/6。等待更久的一方通常可以更少偏离自己的目标方向。两者之和仍为 1。

### 12.4 ORCA 在这里能做什么

ORCA 提供有限时间窗中的主动、互惠避让：在球真正接触前调整速度，让相向流更早分开。它不直接修改位置，不控制路径队列，也没有通口长期占用信息。

当前实现还存在邻居范围和 K 截断，动态平面冲突时允许松弛，所有 agent 又会每 Tick 重新决策。因此最终运动还必须经过实际 dt 范围的连续安全层。

<a id="optimizer"></a>
## 13. 静态硬约束与速度优化器

### 13.1 环境障碍先变成硬平面

[VolumeAvoidanceSolver.SolveJob][solver] 先写静态约束，再追加动态 ORCA 平面。静态预测时间不是配置中的 2 s 动态时间窗，而是：

```text
staticHorizon = max(0.5 s, dt)
```

最先写世界边界的 6 个平面。例如球心距右边界剩余净空为 d，要求 `vx≤d/staticHorizon`，防止速度继续快速指向边界。

然后用 BVH 搜索 `MaxSpeed×staticHorizon` 能及的障碍。对于每个扩张盒子，从球心与盒子的逐轴间隙中选一个轴，构造维持分离的支撑平面。

静态平面容量固定为 38：6 个世界边界，加最多 32 个障碍支撑平面。障碍平面按 Offset 排序保留更紧的项，超出部分计入 `LastStaticTruncations`。

它们是保守速度限制，并不等于精确描述“所有能绕过盒角的速度”。遗漏和近似还会由后续完整 BVH 扫掠处理。

### 13.2 最接近期望速度的可行点

[VolumeVelocityOptimizer.Solve()][optimizer] 实际解决的目标可写成：

```text
minimize |v - preferred|²
subject to |v| ≤ MaxSpeed
           dot(ni, v) ≥ bi
```

初始解是把 Preferred 截到速度球内。如果它满足全部平面，就无需进一步改变。

遇到违反的平面时，把解限制到该平面上：平面与速度球相交得到一个圆盘，在圆盘中找最近 Preferred 的点。若又违反前面的平面，就到两平面交线的一维区间上求最近点，并用更早平面继续裁剪区间。

这是一套逐级降维的几何求解：**三维速度球 → 平面圆盘 → 直线区间**。它没有枚举一大组离散速度候选，也没有在三维速度网格里搜索。

### 13.3 平面冲突时，只松弛动态约束

如果全部静态+动态平面无共同解：

1. 单独求静态硬平面的可行解。
2. 静态也不可行，返回 `Infeasible`。
3. 静态可行，则为动态约束增加统一 slack：`dot(n,v)≥Offset-slack`。
4. 用静态可行解构造一个足够的 slack 上界，做 16 次二分，寻找较小的可行松弛量。
5. 输出保留硬平面的解，状态为 `Fallback`。

因此 Fallback 不代表无视静态障碍。它表示动态预测约束发生冲突，求解器在不放松静态硬约束的前提下做折中。

`hardCount` 用平面排列的前缀区分硬约束，而不是在每次求解时逐个查 `IsStatic`。构建顺序是接口的一部分。

### 13.4 调试时应该看哪种速度和状态

```text
Preferred：路径跟随/交通恢复希望使用的速度
Candidate：平面优化器给出的速度
Final：安全层处理后真正用于积分的速度
```

`SolveStatus` 和残差描述的是平面优化阶段。后续安全层可以把一个 Success 结果减速；也不会因为缩放而重新把状态改成 Fallback。

`CopyDebug()` 把选中 agent 的旧输入位置、Preferred、Candidate、Final、平面、残差和缩放比例复制出来。因此不能用“Success 数量”代替“没有安全限制”，也不能把“候选非零”直接解释为“最终移动”。

<a id="safety"></a>
## 14. 整步扫掠与同步安全缩放

### 14.1 为什么端点没重叠仍然可能碰撞

两个球可能在一帧内对穿，结束时又分开。只检查 t 和 t+dt 两个位置，会漏掉中间接触。

最终安全层检查的是整段直线运动：静态用球心线段对扩张 AABB，动态用两球的相对运动线段。它关注这一小步，而 ORCA 主要负责更长时间窗的主动避让。

### 14.2 第一步：求每个 agent 的静态安全比例

安全 Job 首先验证候选速度有限、当前球心静态合法，然后计算：

```text
end = position + candidateVelocity×dt
fractionStatic = Query.SafeFraction(position, end)
```

这一步使用完整 Native BVH，不受前面最多 32 个障碍平面限制。即使某个支撑平面没有被保留，实际运动段仍会检查该障碍。

### 14.3 第二步：建立安全层自己的动态桶

定义每个 agent 一步可及半径为 `ri+MaxSpeedi×dt`，全体最大值为 M。安全桶边长取：

```text
safetyCellSize = 2M + 0.002 m
```

每个球只需检查自身桶及周围 26 个桶。对于其中的候选对，还用更精确的一步接近界过滤：

```text
|pi-pj| ≤ ri+rj+(MaxSpeedi+MaxSpeedj)×dt+0.002
```

超出这个范围的两球，即使以各自速度上限相向走一步也无法接触。这个范围由物理可达界决定，不读取普通 ORCA 的 `NeighborDistance` 或 K。

Reef 的最大半径上界 0.845 m、最大速度上界 6.25 m/s、dt≈1/30 s，因此安全桶边长上界约 2.109 m；实际使用当前生成的 agent 最大值。它明显不同于普通 8 m 邻居桶。

Reference 后端用全 pair 枚举作对照，JobsBurst 使用这套桶筛选。安全检查不经过普通邻居切片，不会因为 K=48 漏掉第 49 个可能在本步接触的球。

### 14.4 第三步：求相对运动的首次接触

对一对球令：

```text
p = pi - pj
d = (candidateVelocityi - candidateVelocityj)×dt
R = ri + rj
```

本步内相对位置为 `p+t×d`，t∈[0,1]。求接触即解：

```text
|p+t×d|² = (R+0.001)²
aa = dot(d,d)
b  = dot(p,d)
c  = dot(p,p) - (R+0.001)²
```

若 b≥0，两球此刻没有在接近；若判别式小于零，轨迹不会接触；否则计算较早的接触根。实现采用等价形式 `c/(-b+sqrt(b²-aa×c))`，并在接触比例前再退回约 0.0001 m 的相对运动间隔。

若起始间距已经小于实际半径和减容差，安全层报告非法重叠输入。它不会通过瞬移或把球推出障碍来“修复”已经不满足前提的状态。

注意这些余量不同：导航静态净空使用最大体型+0.08 m；动态 ORCA 使用实际半径和+0.08 m；最终两球扫掠使用实际半径和，并加约 0.001 m 接触余量。

### 14.5 核心：为什么不能每个球独立缩放

假设两个球原本以配合好的速度相互错开。A 因墙壁只走一半，B 仍走完整步，B 可能撞上减速后的 A。单独缩放每条轨迹，会改变两者的相对运动，不再是原先安全相对轨迹的前缀。

因此 SafetyJob 在检查所有“本步可能相互影响”的 pair 时，用并查集把它们连成局部组。**即使这一对候选速度本身不会撞，只要初始距离落入一步可及界，也会被连接。**

每个组取所有成员静态/动态安全比例的最小值 α，然后整组同步缩放：

```text
alphaGroup = min(本组每个成员的安全比例)
finalVelocityi = alphaGroup×candidateVelocityi
```

这样，组内任何一对的最终相对轨迹都变成：

```text
p + t×alphaGroup×d
```

它只是原候选相对运动的前 α 段。静态运动也是原线段前缀；不同组之间按照最大可达界本来就不能在本步接触。这解释了同步缩放的依据。

### 14.6 局部同步的代价和可见症状

这是按潜在接触图分组，不是永远缩放全体世界。稀疏场景里组很小；密集队伍可能通过链式关系连成大组，一处小安全比例便影响很多人。

它以保守限速换取同步运动的一致性，可能造成暂时停滞，因此交通恢复仍有价值。

主要统计：

- `LastSafetyScale`：全体最终比例的最小值。
- `LastLimitedAgents`：这一 Tick 被缩放的 agent 数。
- `SafetyLimitedTicks`：至少有人被限制的 Tick 数。
- `LastSafetyPairChecks`：进入 Pair 检查的候选对数量，还包括被精确可及界排除的对。

若 ORCA 约束足够且场景宽松，安全层可以长期返回比例 1。它仍然每步执行，不是遇到报警才临时开启。

这里的连续安全依据建立在静态保守代理、合法初态、球体模型和每步直线运动之上，并受实现的浮点容差影响。它不是对任意动态环境、任意形状或真实鱼身变形的通用证明。

<a id="traffic"></a>
## 15. 拥塞识别、优先级、退让与重规划

### 15.1 为什么安全还不够

两个相向群体都能保持不相撞，却可能在窄口互相挡住。大家的最优局部选择都是低速或停下，局部避障不会自动产生“谁先通过、谁退到旁边”的持久协调。

3D 主线使用 [VolumeTrafficRecovery][traffic] 处理这个问题。它在 ORCA 模式下运行，改变下一步的运动意图和双方避让责任；不瞬移、不删除其他 agent，也不永久改坏静态地图。

它是一套局部启发式恢复机制，没有全局无死锁或无饥饿保证。

### 15.2 第一步：分清等路线与真停滞

每步记录上一位置，判断：

```text
wantsMotion = |preferred|² > 1e-8，且尚未到达
stalled = Tick>0，且本步位置变化 < MaxSpeed×dt×0.1
waiting = wantsMotion && stalled ? waiting+dt : 0
```

因此一个尚未拿到路径、Preferred 为零的 agent，不会仅因静止就积累交通等待。它处于导航排队，不一定是拥塞。

这份检测依据位移大小，没有计算“到目标距离是否减小”。一个持续侧移或绕圈的 agent，只要位移足够大，也不一定会被判为 stalled。

`LongestWait` 保存历史最大等待值，当前等待恢复为零后不会把历史最大值清零。

### 15.3 第二步：等待提高 ORCA 优先级

每 15 Tick 更新一次：

```text
priority = 1 + min(60, waitingSeconds)
```

在当前 30 Hz 下，15 Tick 是 0.5 s；改 dt 后仍是每 15 Tick，不是自动固定 0.5 s。

等待更久，优先级更高，自身 ORCA 分担比例更低。优先级分阶段保持稳定，减少两个 agent 每一步都剧烈改变责任的情况。

但等待清零后，下一次更新会回到 1。它不是不可下降的排队票号，也不是严格先到先服务。

### 15.4 第三步：为高优先级等待者找一个让路者

同样每 15 Tick 执行一轮低频协调，使用轮转游标，最多处理 8 个找到 winner 的候选。对于候选让路者 i：

1. 跳过还在租约或冷却期中的 i。
2. 在 `8×ri` 范围内遍历其他 agent。
3. 只考虑等待至少 1.25 s 的 j。
4. j 的优先级更高，或者优先级相同而稳定 ID 更小，才可以成为 winner。
5. 从符合者中选最高优先级，平手按较小 ID。

候选 i 本身不要求已经停滞，也不要求尚未到达。因此停在别人必经处的已到达 agent 也可以暂时挪开。

这里没有复用普通哈希邻居，winner 选择直接遍历全部 agent。虽然成功处理数限为 8，但轮转扫描的每个候选都可能做全 N 比较，最坏仍有 O(N²) 的低频工作，不能因为有“预算 8”就称它恒定成本。

### 15.5 第四步：选一个临时退让目标

以 winner 的当前位置到最终目标的方向为前向，构造两个垂直方向。依次尝试六个方向：侧向正/负、另一个垂向正/负、前/后。

候选目标距离 i 为 `5×ri`，需要满足：

- i 到目标的整段静态可通。
- 目标与其他当前球心保持 `ri+rj+0.2 m` 间隔。
- 如果其他 agent 有有效退让租约，目标还要与它们的退让目标保持同样间隔。

找到后设置约 2 s 的退让租约；识别到 winner 时也会设置 2 s 冷却，避免每个协调轮次反复选择。

目标点间隔是局部预选检查，不代表其他球未来不会经过该位置。实际退让速度仍要经过 ORCA 和安全扫掠。

### 15.6 租约有什么作用

只临时改一帧方向，下一帧路径跟随又把它拉回原路线，容易抖动。租约让“先去旁边让路”保持一段时间：

```text
lease 有效：Preferred = 朝临时目标的速度
lease 到期：恢复原路径的跟随结果
```

租约有效期间每步重新检查到目标的静态线段；失效则取消。到达临时目标后速度可以变成零，仍保留该租约到期。

它没有给临时目标永久预约整个空间，也没有改写最终 Goal。`targets[]` 是单独的交通状态。

### 15.7 第五步：持续等待触发带惩罚重规划

当 `waiting>3 s`，且不在退让租约或重规划冷却期时，导航允许发起恢复重规划。每 Tick 用另一轮转游标最多处理 4 个。

它在 agent 前方建立一个临时球形惩罚区：

```text
center = position + normalize(当前 Preferred)×4ri
radius = 6ri
有效时间 = 当前仿真时间 + 8 s
重规划冷却 = 当前仿真时间 + 4 s
穿过该区域的图边成本乘 9
```

图边没有被删除。若只有一条通路仍可以经过，只是搜索更愿意绕开拥堵位置。直接连线、路径平滑和局部前视也会考虑惩罚区，避免刚规划出绕路就马上被拉直回拥堵处。

惩罚参数在请求 Begin 时成为该次搜索的参数。它不是一个每步统计全局密度、统一更新全部路径的拥堵场；已经存好的路线也不会在第 8 秒自动恢复成无惩罚最短路，需要后续跟随或新请求逐渐改变。

### 15.8 三层恢复措施怎样配合

```mermaid
flowchart TD
    A[有运动意图但连续位移很小] --> B[累计 waiting]
    B --> C[每 15 Tick 更新优先级]
    C --> D[ORCA 重新分配双方避让责任]
    B --> E[附近高优先级者等待至少 1.25 s]
    E --> F[选择低优先级者临时退让，租约 2 s]
    B --> G[自身等待超过 3 s 且冷却结束]
    G --> H[限频重规划，前方惩罚球有效 8 s]
    D --> I[候选速度与连续安全层]
    F --> I
    H --> J[后续路径跟随]
    J --> I
```

优先级调整是改“谁承担更多避让”；退让租约是改“短时间主动去哪里”；带惩罚重规划是改“接下来整条路线更愿意走哪里”。三个机制互补，不能把所有效果归因于 ORCA。

当前实现中的 1.25/2/3/4/8 s 等阈值大多直接写在 3D 源码里，不是全部可在 Inspector 调整。二维 `DisableTrafficRecovery` 等字段也不会关闭这条 3D 恢复流程。

### 15.9 这些拥塞能力尚未实现

当前没有集中式路口信号、门口容量预约、全局优先级路径规划、时间扩展图或多 agent 联合最优搜索；没有把所有 agent 未来轨迹放进 A*；没有三维全局密度代价场；也没有保证任何布局下最终都能全员通过。

静态目标附近空间不足、极窄通路、相互锁住的大团簇，仍可能持续等待。此时需要结合路径状态、租约、优先级、安全缩放和场景容量判断原因。

<a id="commit"></a>
## 16. 积分、到达、提交与生命周期

### 16.1 积分只有一个公式

[VolumeEulerIntegrator][integrator] 对最终速度执行：

```text
nextPosition = currentPosition + finalVelocity×dt
```

它没有重做避障、查询 Rigidbody 或修正渲染朝向。Reference 顺序执行同一计算；JobsBurst 用并行 Job 写每个 agent 的 nextPosition。

当前运动模型允许每步瞬时改变速度。没有惯性、最大加速度、最大角速度或转弯半径；增加这类约束需要让优化器和安全可达界一起适配，不能只在显示层平滑后就当作仿真满足了动力学限制。

### 16.2 Arrived 不等于从世界中移除

路径跟随在步开始时判断距离；`VolumeRunMetrics.Observe()` 在提交后按最新位置重新判断当前到达。

所以导航的 Arrived 状态与提交后几何统计可能有一步时间差。真正的到达依据是距离目标不超过 `ArrivalDistance`，速度为零本身不代表到达。

已到达 agent 仍进入邻居和避障流程。Preferred 为零时，动态约束可能要求它移动；交通恢复也可给它临时退让目标。被带离终点后会重新请求路线。

必须分别看：

- **首次到达人数**：曾经进过目标范围的人数，只增不减。
- **当前到达人数**：此刻仍在目标范围内的人数，可能下降。
- **首路径就绪人数**：曾经拿到过可用路径的人数，不等于到达人数。
- **Pending**：此刻排队或搜索中，包含后来的重规划，不能直接解释为从未有路。

### 16.3 对外发布的边界

提交完成后，Bootstrap 逐 Tick 发布 `AgentSnapshot`，包含只读 agent 视图、Tick、Generation 和 dt。一个显示帧内追赶两步时也会发布两次。

消费者要在回调返回前复制需要长期保留的数据。`Generation` 用于区分 Reset 前后的世界，即使 Tick 都从 0 开始，也不能混用历史。

快照订阅者异常会被记录，但已经提交的 World 结果不会回滚。表现只消费状态，不参与决定最终运动。

### 16.4 Reset 和释放

Bootstrap 停用、Reset 或失败时释放 World。World 先等待挂起 Job，随后释放状态和邻居缓冲，再释放模块；导航先释放搜索槽，再释放槽借用的地标表和 BVH，归还路径数组。

这一顺序防止 Native 容器已释放而后台 Job 仍在读取。多次 Dispose 在实现约定下应当安全。地图是可共享托管数据，不会随着单个 World 的 Dispose 被逐份销毁。

<a id="example"></a>
## 17. 用一个 agent 串起完整过程

考虑 A 的目标在另一间房，直线被墙阻挡，途中窄口还有迎面而来的 B。

1. **启动**：地图已经保存并加载。A 获得位置、目标、半径和速度上限，当前位置处于最大连通域。
2. **首次请求**：A 没有 RequestId。直达检查失败，进入请求队列，Preferred 暂时为零。
3. **等待服务**：某搜索槽空闲后接收 A。先寻找粗图两端锚点，验证细图连接段和粗图连通域。
4. **跨步搜索**：按最多 256 节点的片段轮转扩展，使用网格距离与 ALT，保留工作区到下一个 Tick。预算用完仍是 Pending。
5. **粗图路线就绪**：回溯、细图几何平滑、保存池化路径、记录首次 ReadyTick。若粗图失败，则由同一槽转细图搜索。
6. **跟随**：取游标后的最多 5 个点，选择可直达的较远点，生成带小侧偏的 Preferred。
7. **局部预测**：动态哈希返回包括 B 在内的最近 K。ORCA 构建半空间，静态平面限制 A 不要冲向洞口侧墙。
8. **速度求解**：若 Preferred 不可行，选速度球内最近的可行速度；动态平面冲突时在保留静态硬平面的前提下松弛。
9. **最终认证**：检查 A 的实际 dt 线段和附近无 K 截断的球对。若 A、B 属于同一潜在接触组，一起使用组最小比例。
10. **推进**：用 Final 积分到 nextPosition，所有 agent 完成后一起交换缓冲。
11. **拥塞时**：若 A 想动却连续低位移，累积 waiting；提高优先级，附近低优先级者可能临时退让。持续超过 3 s 时，A 可能请求绕开前方惩罚球的新路线。
12. **到达后**：A 的 Preferred 通常为零，但仍参与避让。指标分别记录首次到达和当前到达；被带离目标后再返回。

这个例子中的路线等待、拥塞等待和安全限速是三种不同原因，尽管画面上都可能表现为“暂时不动”。

<a id="performance"></a>
## 18. 性能、内存与诊断口径

### 18.1 各阶段主要花费在哪里

| 阶段 | 主要成本与控制方式 |
| --- | --- |
| 离线烘焙 | 体素标记、连通域、BVH、粗图；可使用体素级临时队列 |
| 首次初始化 | 地图解码、地标 Dijkstra、搜索区分配、初态采样与间距检查 |
| 路径搜索 | 有界扩展、堆、哈希查找、26 邻接几何；粗图/ALT/缓存/Burst 减少成本 |
| 路径跟随 | 每 agent 最多 5 点前视和若干 BVH 查询 |
| 普通邻居 | O(N) 建桶，查询成本取决于桶、密度、范围和 K |
| 平面求解 | 每 agent 最多 38+K 个平面；冲突和退化增加降维/松弛工作 |
| 生产安全层 | 静态线段、短程无 K 球对、并查集；密集时组和 pair 工作增多 |
| 交通恢复 | 每步 O(N) 等待维护，低频全局候选比较和目标检查 |
| 积分 | 简单 O(N) 数组处理 |
| 独立质量检查 | 全 pair O(N²)，应明确是否开启及抽样频率 |

因此不能预设 A* 永远最贵，或者空间哈希必然是最大优化点。历史原地图曾由托管 A* 主导；当前 Reef 的已保存报告中，邻居查询均值反而高于导航均值。

### 18.2 内存怎样随参数增长

几项可直接按数组负载估算的数据：

| 数据 | 估算 | 当前例子 |
| --- | --- | --- |
| 细图标签 | `Resolution³×4` | 192³ 为 27 MiB；256³ 为 64 MiB |
| 粗图标签 | `coarseCount×4` | 24³ 为 54 KiB |
| 4 地标距离表 | `4×coarseCount×4` | 24³ 为 216 KiB；托管缓存一份，Jobs 世界再有一份 Native |
| 每搜索槽粗边缓存 | `coarseCount×4` | 24³ 为 54 KiB；32³ 为 128 KiB |
| agent 核心数组 | 约 `92×N` 字节 | 当前结构字段负载，2048 为约 184 KiB |
| 邻居结果 | `8NK+16N` 字节 | 距离和索引为 NK，四类 int 统计为 N |
| 搜索节点池 | 约 `20×SearchCapacity` 字节/槽 | 262144 节点约 5 MiB，还需堆、索引表和回溯区 |
| Native 跟随工作区 | `84×N` 字节 | 5 个 float3 点、两个 int、一个 float4/agent |

上述不是进程峰值内存：没有计入容器内部容量、分配器开销、路径池留存、临时烘焙队列、Unity 缓存等。完整路径按需租用，`PathCapacityBytes` 统计的是已租数组容量，不只是有效路径点数量。

`NavigationVolume.StorageBytes` 也只统计它拥有的标签、盒子、BVH、托管地标和粗图负载，不包括每个 World 的搜索/求解器工作区。

### 18.3 生产安全层与独立诊断不是一回事

[QualityEvaluator][quality] 独立检查全部球对，不复用被 K 截断的邻居结果。它用上一步和当前相对位置求相对运动线段最近点，可以发现一步内对穿。

它还统计终点重叠、无效/不可行/Fallback、邻居截断、最低间距、低速未到达、速度变化等。

关闭 HUD 的独立 O(N²) 诊断，不会关闭生产 SafetyJob；开启它会增加 World 外部观察开销。独立检查能交叉验证生产逻辑，但生产层不能以“下一次诊断会发现”代替本步处理。

### 18.4 五种时间不能混算

- **仿真时间**：Tick×dt，表示运动世界经过多久。
- **墙钟时间**：电脑实际花了多久，可包含观察和输出。
- **CPU Tick**：World.ScheduleStep 到 CompleteStep 的时间。
- **首次路线延迟**：从开始到首次拿到路径的仿真等待，不只是 A* 内核执行时间。
- **到达时间**：路线等待、运动、避让、拥塞的共同结果。

World 的 `ManagedAllocatedBytes` 使用当前主线程分配计数，只覆盖该次核心 Step 的测量区间。它不是“整个 Unity 程序任何线程都零分配”的证明。首次池化路径租用等行为也不能无条件宣称在任何场景都不会产生托管分配。

### 18.5 已保存的 Reef 证据如何读

[2048 报告][reefverification] 对应 2026-10-06 的既有运行；[原始 summary.csv][reefsummary] 为三次 1800 Tick 的记录，使用独立小世界预热、共享解码地图和已预热地标表。它包含首批路径请求，但不是冷启动基准。

| 项目 | 已保存结果 |
| --- | --- |
| CPU Tick P95 | 约 12.830–13.014 ms |
| 导航均值 / 邻居均值 / 避障均值 | 约 1.459 / 4.127 / 1.551 ms |
| 首路径等待 P50 / P95 / 最大 | 1.533 / 3.467 / 3.667 s 仿真时间 |
| 全员当前到达 | Tick 1059，约 35.3 s 仿真时间 |
| 累计扩展 | 84,146 |
| 粗图成功 / 细图回退 | 3508 / 0 |
| 恢复重规划 | 0 |
| 静态扫掠违规 | 每 Tick 检查，记录为 0 |
| 独立动态成对扫掠 | 每 30 Tick 抽样，记录为 0 |

这组记录说明该布局下的大规模运行表现；不能说所有地图都不会堵，也不能用其中的 0 次恢复重规划声称它充分验证了重规划恢复能力。独立动态检查是抽样，不能说已经独立逐步穷举验证了全部球对。

历史 [A* 优化报告][optimizationreport] 和 [首路径收尾报告][closeoutreport] 使用不同的旧地图。后者在相同旧地图和预算上记录最晚首路径从约 68.4 s 降到 9.4 s，展示 ALT 减少总扩展的效果；不能直接拿这些数字与当前 Reef 相除当作同图加速比。

<a id="validation"></a>
## 19. 测试、边界和排查路线

### 19.1 已有测试在验证什么

本次阅读了测试实现，以下是用例的检查目标，不表示本次已重跑通过：

| 范围 | 源码与典型检查 |
| --- | --- |
| 双缓冲与状态机 | [FrameworkContractTests][frameworktests]：提交前输入不变、提交后整体切换、错误生命周期调用被拒绝 |
| 地图和几何 | [Phase3VolumeTests][volumetests]：烘焙往返、校验和、半径不匹配、独立 slab 对照 |
| 三维路线 | 必须改变 Y 的绕障路线、全部平滑段安全、断连/端点/容量/Pending 的区别 |
| 寻路优化 | Reference/Burst、跨片段预算、重复请求、不同惩罚、独立 Dijkstra 成本、ALT 下界、粗外扩端点连接 |
| 动态查询 | 完整 XYZ 高度差、最近 K 截断、哈希与暴力结果一致 |
| ORCA 与优化器 | 双方互反法线、圆锥轴退化有限、速度球投影、动态松弛保留硬平面、独立活动集候选对照 |
| 完整安全链 | 普通邻居范围故意极小时，最终扫掠仍覆盖缺失邻居；Reference/Burst 世界结果在容差内对照 |
| 场景初态 | [ReefVariationTests][reeftests]：跨档位前缀稳定、体型与速度范围、间距、全部 18 区域和 24 通口 |

`TrafficRecoveryTests` 是二维交通模块的专项测试，不能仅凭类名就当成 `VolumeTrafficRecovery` 全部阈值与复杂死锁场景的专项证明。3D 恢复还需要结合世界级用例和有针对性的拥塞场景评估。

### 19.2 agent 不动时按这条顺序查

1. **时钟有没有推进？** 看 Tick、Paused、World 状态、掉 Tick，区别仿真慢与显示慢。
2. **路径是什么状态？** Pending 查队列和扩展预算；InvalidEndpoint 查球心与 Anchor；NoPath 查细图连通域；CapacityExceeded 查容量。
3. **Preferred 是否为零？** 有 Ready 路线还为零时查到达距离、游标、当前连接段和退让目标。
4. **Candidate 是否被改变？** 看静态/动态平面、失败平面、残差和 Fallback。狭窄处可能静态约束就很紧。
5. **Final 比 Candidate 小多少？** 看安全比例、受限人数和潜在接触组，区别几何优化与最终认证限速。
6. **交通有没有进入恢复？** 看 wantsMotion、waiting、15 Tick 优先级更新、租约、冷却和 RecoveryReplans。
7. **是否已经到达但在让路？** 比较首次到达、当前到达与实际距离，不能只看零速或旧路径状态。

### 19.3 改参数时哪些需要重烘焙

| 改动 | 处理 |
| --- | --- |
| 障碍代理布局、世界分辨率、体素尺寸 | 重烘焙，更新 bytes 和烘焙资产 |
| 基础半径、体型变化上限、导航安全余量 | 净空可能变化；重新烘焙，加载端会拒绝不匹配净空 |
| 最大速度、速度差异 | 不改变静态净空；Reset 应用，并重新评估动态范围和拥塞表现 |
| K、邻居范围、动态哈希格大小、ORCA 时间窗 | Reset 创建新 World，验证成本与行为 |
| 搜索槽、容量、预算、启发式权重 | Reset 应用；观察首路径等待与 Tick 成本，注意权重=1 会改变粗图使用条件 |
| 仅改变数量档位 | Reset；地图可复用，但密度、初始化和局部求解成本会变 |

Reef 布局应使用它自己的 Builder 或显式把所需代理传入 `VolumeBake.Bake()`。通用 Phase3 重烘焙菜单会使用 `DenseDemoBoxes`，不能把它当成“保留当前任意障碍布局”的按钮。

`AcceptanceTicks` 是验收/基准运行上限设置，不能用它代替每 Tick A* 扩展预算。

### 19.4 当前设计的实际边界

核心采用有界静态世界、保守 AABB 代理、球体 agent、固定 dt 和每步瞬时速度。没有运行时重烘焙移动障碍、增量地图修复、三维 JPS、D* Lite、共享流场或动力学轨迹规划。

加入移动墙、不同可通过体型、加速度限制或实时地图编辑时，需要同时重新考虑图合法性、地标/边缓存失效、请求取消、静态净空和扫掠可达界。不能只替换一个字段就认为整条链仍成立。

当前架构把决策、求解、安全和提交分开，便于逐层测试；但它没有取消这些层之间的约束。路径最终必须被局部运动接上，局部速度必须通过整步安全，提交后所有人必须看到同一个新状态。

<a id="sources"></a>
## 20. 源码阅读索引

建议先沿“World → Navigation → Solver → Commit”走一遍，再回头看各自的数据结构与几何细节。

| 阅读目标 | 文件与关键入口 |
| --- | --- |
| 场景驱动 | [VolumeSimulationBootstrap][bootstrap]：`ResetSimulation / Update / StepOnce` |
| 3D 组装与初态 | [Phase3ModuleFactory][factory]：`Create`，同文件 `VolumeScenarioInitializer` |
| 阶段接口 | [Contracts/SimulationModules.cs][contracts] |
| 统一推进 | [SimulationWorld][world]：`ScheduleStep / CompleteStep / Dispose` |
| 状态和双缓冲 | [AgentStorage][storage]：`Read / Previous / Commit`；[AgentData][agentdata]；[AgentSnapshot][snapshot] |
| 固定时钟 | [FixedStepClock][clock]：`Advance` |
| 配置 | [SimulationSettings][simsettings]、[ScenarioSettings][scenariosettings]、[VolumeSettings][volumesettings]、[SimulationProfile][profile] |
| 地图和烘焙资产 | [NavigationVolume][volume]、[VolumeBake][bake]、[BakedNavigationVolume][bakedasset] |
| 静态几何与 BVH | [VolumeGeometry / VolumeQuery][geometry] |
| 路径调度和跟随 | [VolumeNavigation][navigation]：`Request / Schedule / FollowJob` |
| A* 参考实现 | [VolumePathfinder][pathfinder]：`Begin / Advance / CopyPath / GridDistance` |
| Burst 搜索 | [BurstVolumePathfinder][burstpathfinder]：`SearchJob / Edges / Heuristic` |
| 地标表 | [VolumeLandmarks][landmarks]：`BuildJob / LowerBound / Bound` |
| 邻居索引 | [SpatialHashNeighborSearch3D][hash]；[BruteForceNeighborSearch / NearestNeighbors][brute]；[NeighborBuffers][neighborbuffers] |
| ORCA 几何 | [OrcaGeometry3D][orcageometry]：`Build / Side` |
| 平面数据和优化 | [VelocityConstraints][constraints]、[VolumeVelocityOptimizer][optimizer] |
| 组合避障和安全认证 | [VolumeAvoidanceSolver][solver]：`SolveJob / SafetyJob / Pair / CopyDebug` |
| 3D 交通 | [VolumeTrafficRecovery][traffic]：`Apply / ShouldReplan / Replanned` |
| 积分 | [VolumeEulerIntegrator][integrator] |
| 观察 | [VolumeRunMetrics][runmetrics]、[QualityEvaluator][quality] |
| 当前布局 | [ReefRouteLayout][layout]、[OceanReefBuilder][reefbuilder] |
| 复现与测量 | [ReefPerformance][reefperformance]、[VALIDATION.md][validationguide] |

[factory]: ../../Assets/RVO/Runtime/Simulation/Phase3ModuleFactory.cs
[world]: ../../Assets/RVO/Runtime/Simulation/SimulationWorld.cs
[contracts]: ../../Assets/RVO/Runtime/Contracts/SimulationModules.cs
[profile]: ../../Assets/RVO/Runtime/Unity/SimulationProfile.cs
[reefprofile]: ../../Assets/RVO/Demo/OceanReef/ReefNavigation.asset
[reefscene]: ../../Assets/RVO/Demo/OceanReef/OceanReefLive.unity
[storage]: ../../Assets/RVO/Runtime/Core/AgentStorage.cs
[agentdata]: ../../Assets/RVO/Runtime/Core/AgentData.cs
[snapshot]: ../../Assets/RVO/Runtime/Core/AgentSnapshot.cs
[bootstrap]: ../../Assets/RVO/Runtime/Unity/VolumeSimulationBootstrap.cs
[clock]: ../../Assets/RVO/Runtime/Simulation/FixedStepClock.cs
[simsettings]: ../../Assets/RVO/Runtime/Core/SimulationSettings.cs
[scenariosettings]: ../../Assets/RVO/Runtime/Scenarios/ScenarioSettings.cs
[volumesettings]: ../../Assets/RVO/Runtime/Navigation/VolumeSettings.cs
[bake]: ../../Assets/RVO/Runtime/Navigation/VolumeBake.cs
[volume]: ../../Assets/RVO/Runtime/Navigation/NavigationVolume.cs
[bakedasset]: ../../Assets/RVO/Runtime/Unity/BakedNavigationVolume.cs
[layout]: ../../Assets/RVO/Editor/ReefRouteLayout.cs
[reefbuilder]: ../../Assets/RVO/Editor/OceanReefBuilder.cs
[geometry]: ../../Assets/RVO/Runtime/Navigation/VolumeGeometry.cs
[navigation]: ../../Assets/RVO/Runtime/Navigation/VolumeNavigation.cs
[pathfinder]: ../../Assets/RVO/Runtime/Navigation/VolumePathfinder.cs
[burstpathfinder]: ../../Assets/RVO/Runtime/Navigation/BurstVolumePathfinder.cs
[landmarks]: ../../Assets/RVO/Runtime/Navigation/VolumeLandmarks.cs
[hash]: ../../Assets/RVO/Runtime/Neighbors/SpatialHashNeighborSearch3D.cs
[brute]: ../../Assets/RVO/Runtime/Neighbors/BruteForceNeighborSearch.cs
[neighborbuffers]: ../../Assets/RVO/Runtime/Neighbors/NeighborBuffers.cs
[orcageometry]: ../../Assets/RVO/Runtime/Avoidance/OrcaGeometry3D.cs
[constraints]: ../../Assets/RVO/Runtime/Avoidance/VelocityConstraints.cs
[optimizer]: ../../Assets/RVO/Runtime/Avoidance/VolumeVelocityOptimizer.cs
[solver]: ../../Assets/RVO/Runtime/Navigation/VolumeAvoidanceSolver.cs
[traffic]: ../../Assets/RVO/Runtime/Navigation/VolumeTrafficRecovery.cs
[integrator]: ../../Assets/RVO/Runtime/Simulation/VolumeEulerIntegrator.cs
[runmetrics]: ../../Assets/RVO/Runtime/Diagnostics/VolumeRunMetrics.cs
[quality]: ../../Assets/RVO/Runtime/Diagnostics/QualityMetrics.cs
[reefverification]: VERIFICATION_REEF_NETWORK2048.md
[reefsummary]: Verification/ReefNetwork2048/Final/summary.csv
[optimizationreport]: VERIFICATION_P3_OPTIMIZATION.md
[closeoutreport]: VERIFICATION_P3_CLOSEOUT.md
[frameworktests]: ../../Assets/RVO/Tests/EditMode/FrameworkContractTests.cs
[volumetests]: ../../Assets/RVO/Tests/EditMode/Phase3VolumeTests.cs
[reeftests]: ../../Assets/RVO/Tests/EditMode/ReefVariationTests.cs
[reefperformance]: ../../Assets/RVO/Editor/ReefPerformance.cs
[validationguide]: VALIDATION.md
