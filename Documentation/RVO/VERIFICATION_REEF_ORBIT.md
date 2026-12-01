# 礁区鱼群环游验证汇总

验证日期为 2026-12-01。使用 Unity 6000.0.63f1 Editor、i7-12650H、Jobs/Burst、场景 seed 7 和 30 Hz 固定步长。三档分别跑完整汇入过程，然后继续运行，直至全员入环后最慢的鱼也累计转过一整圈。实现细节见 [礁区鱼群环游实现](REEF_ORBIT.md)。

## 仿真结果

| 档位 | 首次到达原目标 | 全部汇入环带 | 完整运行 Tick | 环带内比例最低值 | 切向一致性最低值 | Tick P95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 128/128 | 27.47 s | 44.20 s | 3430 | 100% | 0.9942 | 2.06 ms |
| 1024/1024 | 35.40 s | 46.57 s | 3519 | 100% | 0.9988 | 4.60 ms |
| 2048/2048 | 35.47 s | 52.17 s | 3677 | 99.46% | 0.9996 | 11.05 ms |

- 每条鱼在确认原目标首次到达的当步生成了非零的汇入期望速度。满载最长连续低速约 **1.13 s**，按实际速度低于 `0.1 m/s` 统计。
- 三档全程逐 Tick 的独立动态扫掠碰撞计数与静态扫掠违规计数均为 **0**。动态核查使用独立的扫掠排序和相对线段最近点，覆盖被邻居上限截断的鱼对。
- 三档稳态采样均覆盖 **12/12** 扇区。满载方位密度变异系数最高 **0.0851**。环带占比、扇区密度和切向一致性在全员入环后每 30 Tick 采样。
- P95 计时覆盖仿真步骤和阶段同步，排除计数、独立碰撞检查与渲染。满载启动耗时约 **226 ms**，该次运行中的 Tick 主线程托管分配为 **0 B**。满载邻居查询均值 **6.78 ms**，仍是主要阶段开销。

## 回归与实景

- **EditMode 35/35 通过**，包含 Reference 与 Jobs/Burst 即时交接、持续环游、几何拒绝和已有三维导航回归。
- **PlayMode 1/1 通过**，在实际礁区场景检查 2048 条鱼、HUD 与抽样路径，切到 128 档并在首批鱼入环后验证 Reset 清空阶段和进度。
- 在 RTX 4060 Laptop、D3D11、1280×720 的 Editor 实景中检查了环游总览和侧视。两个镜头均在 Tick 1911 确认 2048 条鱼已入环。总览能看见中空轮廓，侧视能看见截面厚度及鱼的间距。90 帧 Editor 提交间隔 P95 分别为 **12.58 ms** 和 **12.16 ms**，该指标反映此 Editor 取景方式下的帧节奏。GPU 执行耗时和发布版帧率需要单独测量。

## 复现入口

使用 [ReefOrbitVerification.Run](../../Assets/RVO/Editor/ReefOrbitVerification.cs) 执行三档纯仿真并生成各档汇总 CSV。传入 `-reef-output` 可指定结果目录，`-orbit-agents 128,1024,2048` 指定档位。逐 Tick 动态核查默认开启。

```powershell
Unity.exe -batchmode -nographics -quit -projectPath <项目路径> --burst-force-sync-compilation -executeMethod Rvo.Editor.ReefOrbitVerification.Run -reef-output <结果目录> -logFile <日志路径>
```

实景使用 [OceanVisualCapture.Begin](../../Assets/RVO/Editor/OceanVisualCapture.cs)，传入 `-rvo-scene Assets/RVO/Demo/OceanReef/OceanReefLive.unity -rvo-shot 3 -rvo-capture-tick 1900 -rvo-capture <输出目录>` 捕获环游总览。镜头编号 `4` 为侧视。固定 Tick 取景会推进到目标 Tick，恢复运行后跳过首 12 帧，记录 90 帧的 Editor 画面间隔并保存取景画面。
