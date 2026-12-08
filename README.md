# FarmTogether2.QoLMod

`FarmTogether2.QoLMod` 是 Farm Together 2 的 BepInEx 6 IL2CPP 插件。源代码版本为 `1.0.3`。插件分别控制步行、手动拖拉机和自动拖拉机的移动速度与作业速度，并提供游戏内快捷键。

## 兼容范围

- 托管功能适配 Steam build：`26706497`
- Unity：`2022.3.62f2`
- IL2CPP metadata：`v31`
- 插件目标框架：`.NET 6`
- BepInEx：`6.0.0-be.755`，Unity IL2CPP x64 版本

三处原生补丁已按 Steam build `26706497` 的 `GameAssembly.dll` 唯一常量位置适配。启动时会先核对游戏文件指纹；指纹不匹配只会关闭这些 RVA 写入，不会停用整个插件，Harmony 与托管速度功能仍会继续加载。指纹通过后仍会检查 RVA 范围和目标浮点值。具体约束见 [RVA 兼容说明](docs/RVA-COMPATIBILITY.md)。

## 功能

- 独立调整步行、手动拖拉机和自动拖拉机倍率。
- 同时调整拖拉机移动速度与耕地、播种、浇水、收获等作业速度。
- 可选解除作业频率限制；多个采用相同机制的插件会协调 `Player.SkipWorkThrottle` 的全局状态，避免某个插件关闭功能时影响仍需该开关的插件。
- 自动拖拉机优先使用经过原始值核对的内部速度与作业间隔补丁。只有确认原生补丁干净停用后，插件才改用字段级速度调整；原生状态不确定或目标值已有其他代码修改时，不会叠加备用路径。
- 提供手动拖拉机和自动拖拉机的实验性物理速度选项。

## 安装

1. 下载 [BepInEx Unity IL2CPP 6.0.0-be.755 Windows x64 官方构建](https://builds.bepinex.dev/projects/bepinex_be/755/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.755%2B3fab71a.zip)。安装方式以 [BepInEx 官方 Unity IL2CPP 指南](https://docs.bepinex.dev/master/articles/user_guide/installation/unity_il2cpp.html)为准。
2. 将 BepInEx 解压到游戏根目录并启动游戏一次，让 BepInEx 完成初始化。
3. 将 `FarmTogether2.QoLMod.dll` 放入 `BepInEx/plugins/FarmTogether2.QoLMod/`。
4. 启动游戏，在 `BepInEx/LogOutput.log` 中确认出现 `Plugin FarmTogether2.QoLMod v1.0.3 is active`，以及原生文件匹配 Steam build `26706497` 的兼容日志。

不要把 `FarmTogether2.GameApi.Ref`、ModKit stub、BepInEx interop DLL 或游戏 DLL 放进插件目录。

卸载时删除 `BepInEx/plugins/FarmTogether2.QoLMod/FarmTogether2.QoLMod.dll`。也可以删除空的 `FarmTogether2.QoLMod` 目录。

## 快捷键

| 操作 | 默认按键 | 行为 |
|---|---:|---|
| 启用或停用加速 | `F8` | 切换 `General.Enabled`，并同步全局作业频率开关 |
| 提高倍率 | `=` / `+` | 按 `Hotkeys.MultiplierStep` 提高当前模式的倍率 |
| 降低倍率 | `-` | 按 `Hotkeys.MultiplierStep` 降低当前模式的倍率 |

“当前模式”按角色状态区分为步行、手动拖拉机和自动拖拉机。三个倍率分别保存，范围固定为 `1.0` 至 `20.0`。

## 配置

### General

| 键 | 默认值 | 说明 |
|---|---:|---|
| `Enabled` | `true` | 总开关。`F8` 默认切换此项。 |
| `ShowTogglePopup` | `true` | 快捷键操作后显示约两秒的屏幕提示。若当前游戏 build 不支持对应 IMGUI 调用，插件会停用本次会话的提示，快捷键仍可使用。 |

### Hotkeys

| 键 | 默认值 | 说明 |
|---|---:|---|
| `ToggleKey` | `F8` | 启用或停用加速。 |
| `SpeedUpKey` | `Equals` | 提高当前模式的倍率。主键盘上的 `=` 与 `+` 使用同一按键码。 |
| `SpeedDownKey` | `Minus` | 降低当前模式的倍率。 |
| `MultiplierStep` | `0.5` | 每次调整倍率的增量。 |

### Speed

| 键 | 默认值 | 说明 |
|---|---:|---|
| `WalkSpeedMultiplier` | `2.0` | 步行速度倍率，范围 `1.0` 至 `20.0`。 |
| `ManualTractorMultiplier` | `3.0` | 手动拖拉机的移动与作业倍率，范围 `1.0` 至 `20.0`。作业间隔按相同倍率缩短。 |
| `AutoTractorMultiplier` | `4.0` | 自动拖拉机的移动与作业倍率，范围 `1.0` 至 `20.0`。启用实验性停顿加速时也用于缩短等待。 |
| `MaxMovementSpeedCap` | `12.0` | `RespectAntiCheatCap=false` 时替换最大绝对移动速度。生效值限制在 `7.7` 至 `20.0`。该值约束步行和手动拖拉机，不控制自动拖拉机的独立路径。过高可能导致抖动或停滞。 |

### Tractor

| 键 | 默认值 | 说明 |
|---|---:|---|
| `RespectAntiCheatCap` | `false` | 设为 `true` 后保留游戏的速度、作业间隔和作业频率限制，不启用原生速度上限补丁。 |
| `BypassWorkThrottle` | `true` | `Enabled=true` 且 `RespectAntiCheatCap=false` 时解除作业频率限制。 |
| `EnableMovementBoost` | `true` | 通过角色控制器的 `WalkingSpeed` 调整移动速度。 |
| `EnableManualPhysicalMovementBoost` | `false` | 实验性调整手动拖拉机的水平物理速度。此项还要求 `EnableMovementBoost=true`。底层钩子只在启动时按此值注册，修改后须重启游戏；移动卡住时应保持关闭。 |
| `ManualPhysicalSpeedCap` | `10.0` | 手动拖拉机的最大水平物理速度。大于 `0` 时作为额外配置上限；设为 `0` 时不施加这项上限。`RespectAntiCheatCap=true` 时仍受 `7.7` 限制。若只需 `WalkingSpeed` 调整，应把 `EnableManualPhysicalMovementBoost` 设为 `false`。 |
| `EnableAutoMovementBoost` | `true` | 调整自动拖拉机的内部移动速度。自动模式不依赖普通拖拉机的 `WalkingSpeed` 路径。 |
| `EnableAutoPhysicalMovementBoost` | `false` | 在 `LocalPlayer.Update` 后主动缩放自动模式的实际 `OverrideVelocity`。此项还要求 `EnableAutoMovementBoost=true`，不注册任何 `ref Vector3` 或全局 KCC 回调。 |
| `AutoPhysicalSpeedCap` | `5.5` | 自动拖拉机的最大水平实际速度。大于 `0` 时作为额外配置上限；设为 `0` 时按倍率完整缩放。`RespectAntiCheatCap=true` 时仍受 `7.7` 限制。较高数值可能越过目标点。 |
| `EnableAutoInternalClampPatch` | `true` | 修改 `LocalPlayer.Update` 中自动拖拉机的速度上限与作业间隔下限。此路径不修改物理控制器。 |
| `AutoInternalSpeedCap` | `7.7` | 自动拖拉机内部速度上限，运行时限制在 `3.75` 至 `16.0`。 |
| `AutoInternalWorkIntervalFloor` | `0.02` | 自动拖拉机内部作业间隔下限，运行时限制在 `0.001` 至 `0.176`。 |

### Experimental

| 键 | 默认值 | 说明 |
|---|---:|---|
| `EnableAutoStopBoost` | `false` | 按自动拖拉机倍率缩短自动作业停顿。自动拖拉机卡住时应保持关闭。`RespectAntiCheatCap=true` 时不生效。 |

### Debug

| 键 | 默认值 | 说明 |
|---|---:|---|
| `DebugLog` | `false` | 输出移动、作业和自动拖拉机诊断信息。同一 callback 来源的高频日志约每秒最多输出一次。排查完成后应关闭。 |

## 单人和多人模式

默认配置面向单人游戏：`RespectAntiCheatCap=false`，允许原生速度上限补丁并解除作业频率限制。

多人游戏不会自动切换配置。保守设置是把 `RespectAntiCheatCap` 设为 `true`：移动速度限制为 `7.7`，拖拉机作业速度限制为 `3.125`，作业间隔不低于 `0.176`，同时保留游戏的作业频率限制。

Harmony callback 安装在整个游戏进程中。`TractorWorkSpeed`、`TractorWorkInterval`、`CheckWorkThrottle` 和 `Player.SkipWorkThrottle` 是静态或全局路径，不按玩家实例隔离；部分移动与自动拖拉机路径会在取得 `LocalPlayer` 后跳过 `IsRemote` 实例。因此，本插件不保证多人会话中的远端模拟或主机状态完全不受影响。

能实时写入 BepInEx `ConfigEntry` 的配置界面修改以下项目时，插件会立即重新核对相关原生补丁、共享作业频率状态和受管字段：`Enabled`、`RespectAntiCheatCap`、`BypassWorkThrottle`、`EnableMovementBoost`、`ManualPhysicalSpeedCap`、`EnableAutoMovementBoost`、`EnableAutoPhysicalMovementBoost`、`AutoPhysicalSpeedCap`、`EnableAutoInternalClampPatch`、`AutoInternalSpeedCap`、`AutoInternalWorkIntervalFloor`、`EnableAutoStopBoost`、`MaxMovementSpeedCap`。只有 `EnableManualPhysicalMovementBoost` 决定低层手动速度 Harmony 钩子是否注册，修改后必须重启游戏才能完整生效。直接编辑配置文件时，应在启动游戏前完成修改。

停用功能或卸载插件时，插件只恢复仍保持本插件上次写入值的原生常量和游戏字段。若目标原生常量在首次核对时就不是游戏原始值，或在补丁生效后又被其他代码修改，插件会保留现值，不取得恢复义务，并阻止可能叠加的字段级备用路径。外部值全部回到游戏原始值后，后续核对会恢复正常；单纯存在外部值不会导致卸载失败。

原生写入或回读失败后，若事务完整回滚，插件不会留下待清理状态。只有回滚不完整，或内存页保护属性尚未恢复时，插件才保留待清理状态；清理未完成时，卸载返回失败，后续仍可重试。两个原生补丁组共用内存写入器，因此页保护恢复失败会暂时阻止两组继续核对，但不会让未写过的补丁组永久承担恢复义务。

共享作业频率状态写入失败时，本次运行时核对返回失败，插件不会继续启用 callback。写入和回滚都失败时，插件保留恢复标记；后续配置变更或卸载会重试同步。运行期间发生这类失败时，callback 会立即停用，直到后续核对成功。

## 开发者构建

仓库通过锁定的 FarmTogether2-ModKit 支持 Hosted 与 LocalInterop 两种构建模式：

```powershell
pwsh ./scripts/build.ps1 -GameApiMode Hosted -Configuration Release
pwsh ./scripts/build.ps1 -GameApiMode LocalInterop -Configuration Release -InteropDir '<absolute-path-to-BepInEx/interop>'
```

Hosted 模式不读取本机游戏文件，也不会部署插件；LocalInterop 模式使用指定的真实 interop 程序集验证编译结果。

## 归属与许可

本项目由社区维护，与 Milkstone Studios 或 Farm Together 2 官方无隶属、授权或背书关系。游戏名称及相关商标归其权利人所有。

源代码按 [MIT License](LICENSE) 发布。
