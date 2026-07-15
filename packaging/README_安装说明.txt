FarmTogether2.QoLMod 1.0.0 安装说明
===================================

兼容范围
--------
Steam build 23821227
Unity 2022.3.62f2
IL2CPP metadata v31

前置条件
--------
安装 BepInEx 6.0.0-be.755 的 Unity IL2CPP x64 版本，并先启动游戏一次完成初始化。

BepInEx Unity IL2CPP 6.0.0-be.755 Windows x64 官方下载：
https://builds.bepinex.dev/projects/bepinex_be/755/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.755%2B3fab71a.zip

BepInEx 官方 Unity IL2CPP 安装指南：
https://docs.bepinex.dev/master/articles/user_guide/installation/unity_il2cpp.html

安装
----
将 FarmTogether2.QoLMod.dll 放入：
BepInEx/plugins/FarmTogether2.QoLMod/FarmTogether2.QoLMod.dll

启动游戏后，在 BepInEx/LogOutput.log 中确认出现：
Plugin FarmTogether2.QoLMod v1.0.0 is active
若日志只有 remains inactive，说明插件没有启用。

不要把 FarmTogether2.GameApi.Ref、ModKit stub、BepInEx interop DLL 或游戏 DLL 复制到 BepInEx/plugins。

卸载
----
删除：
BepInEx/plugins/FarmTogether2.QoLMod/FarmTogether2.QoLMod.dll

也可以删除空的 FarmTogether2.QoLMod 目录。

快捷键
------
F8：启用或停用加速
= / +：提高当前模式的倍率
-：降低当前模式的倍率

默认配置面向单人游戏。多人游戏不会自动切换配置；保守设置是把 RespectAntiCheatCap 设为 true。
直接编辑配置文件时，应在启动游戏前完成修改。能实时写入 BepInEx ConfigEntry 的配置界面修改以下项目时，插件会立即重新核对相关状态：
Enabled、RespectAntiCheatCap、BypassWorkThrottle、EnableMovementBoost、EnableManualPhysicalMovementBoost、
ManualPhysicalSpeedCap、EnableAutoMovementBoost、EnableAutoPhysicalMovementBoost、AutoPhysicalSpeedCap、
EnableAutoInternalClampPatch、AutoInternalSpeedCap、AutoInternalWorkIntervalFloor、EnableAutoStopBoost、MaxMovementSpeedCap。

三处原生浮点补丁仅适配 Steam build 23821227。插件启动时先核对 GameAssembly.dll 和 global-metadata.dat 的 SHA-256；
文件缺失、读取失败或哈希不符时，插件保持停用。哈希通过后还会核对 RVA 范围和浮点值。
任何不是游戏原始值、也不是本插件所持有值的原生常量都会阻止可能叠加的备用路径。插件保留这些外部值，不取得恢复义务；
外部值回到游戏原始值后，后续核对会恢复正常，单纯存在外部值不会导致卸载失败。
停用或卸载时，插件只恢复仍保持本插件上次写入值的状态。写入失败但事务完整回滚时，不会留下待清理状态；
只有回滚不完整或内存页保护属性尚未恢复时，卸载才返回失败，后续仍可重试。共享的页保护恢复失败只会暂时阻止其他未写入的补丁组。

Harmony callback 安装在整个游戏进程中，作业速度、作业间隔和 Player.SkipWorkThrottle 属于静态或全局路径。
插件不保证多人会话中的远端模拟或主机状态完全不受影响。

手动物理速度调整还要求 EnableMovementBoost=true，自动物理速度调整还要求 EnableAutoMovementBoost=true。
ManualPhysicalSpeedCap 或 AutoPhysicalSpeedCap 设为 0 时不施加额外配置上限。RespectAntiCheatCap=true 时仍受 7.7 限制。
