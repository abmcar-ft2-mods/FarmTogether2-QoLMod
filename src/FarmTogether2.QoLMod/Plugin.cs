using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;            // IL2CPP flavor: provides BasePlugin (NOT BaseUnityPlugin)
using HarmonyLib;                      // HarmonyX (HarmonyLib), transitive via the BepInEx NuGet package
using Logic;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;                     // Input / KeyCode / OnGUI / Time — from BepInEx/interop

// FarmTogether2.QoLMod — Tractor Speed mod
// ------------------------------------------------------------------
// Patches two static methods on GameGlobals.Game (verified from dump/dump.cs):
//   public static float TractorWorkSpeed(FarmFeatureLevel tractorLevel)              (higher = faster)
//   public static float TractorWorkInterval(FarmFeatureLevel tractorLevel, bool useLegacy)  (lower = faster)
//
// Implementation notes:
//   * SpeedMultiplier can go up to 10 (MaxMultiplier).
//   * RespectAntiCheatCap defaults FALSE (solo) so the multiplier truly applies.
//   * Patches are applied one by one so an optional movement/auto hook cannot prevent
//     the core work-speed hooks from loading.
//   * BypassWorkThrottle sets Player.SkipWorkThrottle = true to skip the game's
//     action-frequency throttle (WorkSpeedThrottle: >20 works / 5s self-limits you).
//
// SAFETY: this anti-cheat is CLIENT-SIDE self-throttling only — it never bans,
// reports, or touches Steam VAC. Risk solo = none. In multiplayer the host can see a
// "throttled" broadcast and may kick you, but your account is never penalized.
// Hotkeys (rebindable in cfg): F8 toggle, '='/'+' faster, '-' slower.

namespace FarmTogether2.QoLMod
{
    [BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
    public class Plugin : BasePlugin
    {
        internal static new ManualLogSource Log = null!;

        internal static ConfigEntry<bool>    Enabled = null!;
        internal static ConfigEntry<float>   TractorSpeedMultiplier = null!;
        internal static ConfigEntry<bool>    RespectAntiCheatCap = null!;
        internal static ConfigEntry<bool>    BypassWorkThrottle = null!;
        internal static ConfigEntry<bool>    EnableMovementBoost = null!;
        internal static ConfigEntry<bool>    EnableManualPhysicalMovementBoost = null!;
        internal static ConfigEntry<float>   ManualPhysicalSpeedCap = null!;
        internal static ConfigEntry<bool>    EnableAutoMovementBoost = null!;
        internal static ConfigEntry<bool>    EnableAutoPhysicalMovementBoost = null!;
        internal static ConfigEntry<float>   AutoPhysicalSpeedCap = null!;
        internal static ConfigEntry<bool>    EnableAutoInternalClampPatch = null!;
        internal static ConfigEntry<float>   AutoInternalSpeedCap = null!;
        internal static ConfigEntry<float>   AutoInternalWorkIntervalFloor = null!;
        internal static ConfigEntry<bool>    EnableAutoStopBoost = null!;
        internal static ConfigEntry<KeyCode> ToggleKey = null!;
        internal static ConfigEntry<KeyCode> SpeedUpKey = null!;
        internal static ConfigEntry<KeyCode> SpeedDownKey = null!;
        internal static ConfigEntry<float>   MultiplierStep = null!;
        internal static ConfigEntry<bool>    ShowTogglePopup = null!;
        internal static ConfigEntry<bool>    DebugLog = null!;

        // Anti-cheat limits from GameGlobals.Game (dump.cs ~3399-3405) — used only when
        // RespectAntiCheatCap is true.
        internal const float TractorWorkSpeed_Max         = 3.125f;
        internal const float TractorWorkInterval_MinLimit = 0.176f;
        internal const float MovementSpeed_AntiCheatMax   = 7.7f;
        internal const float AutoInternalSpeedCap_Max     = 10.0f;
        internal const float AutoTractorMinimumStopTime   = 0.5f;
        internal const float AutoTractorLerpTargetRatio   = 3.0f;
        internal const float AutoInternalSpeedCap_Default = 3.125f;
        internal const float AutoInternalWorkIntervalFloor_Default = 0.176f;

        private const int GameAssembly_AutoWorkIntervalFloor_Rva = 0x1A49614;
        private const int GameAssembly_AutoSpeedCap_Rva = 0x1A49618;
        private const uint PageExecuteReadWrite = 0x40;

        // Hotkey adjust range. Upper bound is generous now that the cap is opt-in.
        internal const float MinMultiplier = 1.0f;
        internal const float MaxMultiplier = 10.0f;

        private readonly Harmony _harmony = new Harmony(MyPluginInfo.PLUGIN_GUID);
        private static readonly Dictionary<int, double> LastAdjustedAutoStarts = new Dictionary<int, double>();
        private static readonly Dictionary<int, AutoSpeedSnapshot> LastAdjustedAutoSpeeds = new Dictionary<int, AutoSpeedSnapshot>();
        private static PropertyInfo? _autoTractorStartTimeProperty;
        private static PropertyInfo? _autoTractorSpeedProperty;
        private static PropertyInfo? _autoTractorSpeedLerpProperty;
        private static bool _warnedAutoTractorStartTime;
        private static bool _warnedAutoMovementFields;
        private static float _lastAutoMovementDebugLog = -999f;
        private static float _lastAutoVelocityDebugLog = -999f;
        private static float _lastAutoDiagnosticsLog = -999f;
        private static float _lastManualDiagnosticsLog = -999f;
        private static FieldInfo? _controllerTargetSpeedField;
        private static FieldInfo? _controllerTargetSpeedLerpField;

        public override void Load()
        {
            Log = base.Log;

            Enabled = Config.Bind("General", "Enabled", true,
                "Master switch for the tractor boost. Toggled in-game with ToggleKey.");
            ToggleKey = Config.Bind("Hotkeys", "ToggleKey", KeyCode.F8,
                "Turn the tractor boost on/off while playing.");
            SpeedUpKey = Config.Bind("Hotkeys", "SpeedUpKey", KeyCode.Equals,
                "Raise the speed multiplier by MultiplierStep (default '=' / '+').");
            SpeedDownKey = Config.Bind("Hotkeys", "SpeedDownKey", KeyCode.Minus,
                "Lower the speed multiplier by MultiplierStep (default '-').");
            MultiplierStep = Config.Bind("Hotkeys", "MultiplierStep", 0.5f,
                "How much each SpeedUp/SpeedDown press changes the multiplier.");
            ShowTogglePopup = Config.Bind("General", "ShowTogglePopup", true,
                "Briefly show an on-screen message when you press a hotkey.");
            DebugLog = Config.Bind("Debug", "DebugLog", false,
                "Log each tractor-speed patch call (throttled ~1/sec). Turn off once happy.");
            TractorSpeedMultiplier = Config.Bind("Tractor", "SpeedMultiplier", 4.0f,
                $"Tractor movement/work/auto-mode multiplier. Work interval is divided by the same value. " +
                $"In-game adjustable with SpeedUp/SpeedDown (clamped to {MinMultiplier}..{MaxMultiplier}).");
            RespectAntiCheatCap = Config.Bind("Tractor", "RespectAntiCheatCap", false,
                "TRUE = conservative multiplayer-style mode: clamp boosted values to the game's limits and " +
                "do not bypass the auto/work throttle. FALSE = let the multiplier fully apply (recommended solo).");
            BypassWorkThrottle = Config.Bind("Tractor", "BypassWorkThrottle", true,
                "Skip the game's action-frequency throttle (Player.SkipWorkThrottle) so rapid work isn't " +
                "self-limited. Only applied when RespectAntiCheatCap is FALSE.");
            EnableMovementBoost = Config.Bind("Tractor", "EnableMovementBoost", true,
                "Boost tractor movement by scaling the character controller's tractor walking speed. " +
                "This avoids the unsafe low-level velocity hook.");
            EnableManualPhysicalMovementBoost = Config.Bind("Tractor", "EnableManualPhysicalMovementBoost", false,
                "Experimental: boost manual tractor's actual movement velocity. Leave false if movement gets stuck.");
            ManualPhysicalSpeedCap = Config.Bind("Tractor", "ManualPhysicalSpeedCap", 10.0f,
                "Maximum actual horizontal speed for manually driven tractor. Set 0 to only use WalkingSpeed scaling.");
            EnableAutoMovementBoost = Config.Bind("Tractor", "EnableAutoMovementBoost", true,
                "Boost auto-tractor movement by scaling LocalPlayer autoTractorSpeed properties. " +
                "This is separate because auto mode does not use normal tractor WalkingSpeed.");
            EnableAutoPhysicalMovementBoost = Config.Bind("Tractor", "EnableAutoPhysicalMovementBoost", false,
                "Boost the actual auto-tractor physics velocity with a separate safety cap. " +
                "Turn this off if auto tractor stops moving.");
            AutoPhysicalSpeedCap = Config.Bind("Tractor", "AutoPhysicalSpeedCap", 5.5f,
                "Maximum horizontal physics speed for auto tractor. Higher is faster but can overshoot targets and get stuck.");
            EnableAutoInternalClampPatch = Config.Bind("Tractor", "EnableAutoInternalClampPatch", true,
                "Patch LocalPlayer.Update's hardcoded auto-tractor speed/interval clamps. " +
                "This is the preferred auto-mode speed path; it does not touch the physics controller.");
            AutoInternalSpeedCap = Config.Bind("Tractor", "AutoInternalSpeedCap", MovementSpeed_AntiCheatMax,
                "Replacement for LocalPlayer.Update's hardcoded auto-tractor speed cap (vanilla 3.125). " +
                "7.7 is the conservative movement limit; higher can overshoot turns/tiles.");
            AutoInternalWorkIntervalFloor = Config.Bind("Tractor", "AutoInternalWorkIntervalFloor", 0.02f,
                "Replacement for LocalPlayer.Update's hardcoded auto-tractor work interval floor (vanilla 0.176).");
            EnableAutoStopBoost = Config.Bind("Experimental", "EnableAutoStopBoost", false,
                "Experimental auto-tractor stop-time boost. Leave FALSE if auto tractor gets stuck.");

            TractorSpeedMultiplier.Value = ClampMultiplier(TractorSpeedMultiplier.Value);

            Log.LogInfo($"Plugin {MyPluginInfo.PLUGIN_NAME} v{MyPluginInfo.PLUGIN_VERSION} " +
                        $"({MyPluginInfo.PLUGIN_GUID}) is loaded!");

            ApplyAutoInternalClampPatch();

            PatchGameplay();

            ApplyWorkThrottleBypass();

            Log.LogInfo($"Patches applied. Tractor x{TractorSpeedMultiplier.Value}, " +
                        $"clamp={(RespectAntiCheatCap.Value ? "ON(3.125)" : "OFF")}, " +
                        $"throttleBypass={BypassWorkThrottle.Value}, " +
                        $"autoPhysics={(EnableAutoPhysicalMovementBoost.Value ? AutoPhysicalSpeedCap.Value.ToString("F1") : "OFF")}, " +
                        $"autoInternal={(EnableAutoInternalClampPatch.Value && !RespectAntiCheatCap.Value ? $"{AutoInternalSpeedCap.Value:F2}/{AutoInternalWorkIntervalFloor.Value:F3}" : "OFF")}. " +
                        $"Keys: Toggle={ToggleKey.Value}, Up={SpeedUpKey.Value}, Down={SpeedDownKey.Value}. " +
                        $"Currently {(Enabled.Value ? "ON" : "OFF")}.");

            AddComponent<HotkeyBehaviour>();
        }

        // Player.SkipWorkThrottle is a public static bool (global namespace, dump.cs ~22503).
        // Wrapped in try/catch in case Il2CppInterop resolves the type differently.
        internal static void ApplyWorkThrottleBypass()
        {
            try
            {
                Player.SkipWorkThrottle = BypassWorkThrottle.Value && Enabled.Value && !RespectAntiCheatCap.Value;
                Log.LogInfo($"[throttle] Player.SkipWorkThrottle = {Player.SkipWorkThrottle}");
            }
            catch (System.Exception e)
            {
                Log.LogWarning($"[throttle] Could not set Player.SkipWorkThrottle: {e.Message}");
            }
        }

        internal static void ApplyAutoInternalClampPatch()
        {
            if (!EnableAutoInternalClampPatch.Value)
            {
                Log.LogInfo("[auto-internal] LocalPlayer.Update clamp patch disabled.");
                return;
            }

            if (RespectAntiCheatCap.Value)
            {
                Log.LogInfo("[auto-internal] LocalPlayer.Update clamp patch skipped because RespectAntiCheatCap is true.");
                return;
            }

            try
            {
                IntPtr gameAssembly = FindModuleBase("GameAssembly.dll");
                if (gameAssembly == IntPtr.Zero)
                {
                    Log.LogWarning("[auto-internal] GameAssembly.dll module not found.");
                    return;
                }

                float speedCap = Clamp(AutoInternalSpeedCap.Value, AutoInternalSpeedCap_Default, AutoInternalSpeedCap_Max);
                float intervalFloor = Clamp(AutoInternalWorkIntervalFloor.Value, 0.001f, AutoInternalWorkIntervalFloor_Default);

                PatchFloat(gameAssembly, GameAssembly_AutoSpeedCap_Rva, speedCap,
                    AutoInternalSpeedCap_Default, "auto speed cap");
                PatchFloat(gameAssembly, GameAssembly_AutoWorkIntervalFloor_Rva, intervalFloor,
                    AutoInternalWorkIntervalFloor_Default, "auto work interval floor");
            }
            catch (Exception e)
            {
                Log.LogWarning($"[auto-internal] Could not patch LocalPlayer.Update clamps: {e}");
            }
        }

        private static float Clamp(float value, float min, float max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static IntPtr FindModuleBase(string moduleName)
        {
            using Process process = Process.GetCurrentProcess();
            foreach (ProcessModule module in process.Modules)
            {
                if (string.Equals(module.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase))
                    return module.BaseAddress;
            }

            return IntPtr.Zero;
        }

        private static void PatchFloat(IntPtr moduleBase, int rva, float replacement, float expectedOriginal, string label)
        {
            IntPtr address = IntPtr.Add(moduleBase, rva);
            byte[] currentBytes = new byte[sizeof(float)];
            Marshal.Copy(address, currentBytes, 0, currentBytes.Length);
            float current = BitConverter.ToSingle(currentBytes, 0);

            if (Math.Abs(current - replacement) < 0.000001f)
            {
                Log.LogInfo($"[auto-internal] {label} already patched at RVA 0x{rva:X}: {current:F6}");
                return;
            }

            if (Math.Abs(current - expectedOriginal) > 0.001f)
            {
                Log.LogWarning($"[auto-internal] {label} at RVA 0x{rva:X} expected {expectedOriginal:F6}, found {current:F6}; patching anyway.");
            }

            byte[] replacementBytes = BitConverter.GetBytes(replacement);
            if (!VirtualProtect(address, (UIntPtr)replacementBytes.Length, PageExecuteReadWrite, out uint oldProtect))
                throw new InvalidOperationException($"VirtualProtect failed for {label} at RVA 0x{rva:X}");

            try
            {
                Marshal.Copy(replacementBytes, 0, address, replacementBytes.Length);
            }
            finally
            {
                VirtualProtect(address, (UIntPtr)replacementBytes.Length, oldProtect, out _);
            }

            Log.LogInfo($"[auto-internal] Patched {label} at RVA 0x{rva:X}: {current:F6} -> {replacement:F6}");
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

        internal static float ClampMultiplier(float v)
        {
            if (v < MinMultiplier) v = MinMultiplier;
            if (v > MaxMultiplier) v = MaxMultiplier;
            return Mathf.Round(v * 100f) / 100f;
        }

        private void PatchGameplay()
        {
            int patched = 0;
            if (PatchPostfix(typeof(GameGlobals.Game), "TractorWorkSpeed", typeof(TractorWorkSpeed_Patch), nameof(TractorWorkSpeed_Patch.Postfix), true)) patched++;
            if (PatchPostfix(typeof(GameGlobals.Game), "TractorWorkInterval", typeof(TractorWorkInterval_Patch), nameof(TractorWorkInterval_Patch.Postfix), true)) patched++;
            if (BypassWorkThrottle.Value && PatchPostfix(typeof(Player), "CheckWorkThrottle", typeof(WorkThrottle_Patch), nameof(WorkThrottle_Patch.Postfix), false)) patched++;
            if (EnableMovementBoost.Value &&
                PatchPostfix(typeof(LocalPlayer), "updateCharacterControllerParameters", typeof(CharacterControllerSpeed_Patch), nameof(CharacterControllerSpeed_Patch.Postfix), false)) patched++;
            else if (!EnableMovementBoost.Value) Log.LogInfo("Tractor movement boost disabled.");

            if (EnableMovementBoost.Value && EnableManualPhysicalMovementBoost.Value &&
                PatchPostfix(typeof(MilkCharacterController), "updateMovement", typeof(ManualMovementVelocity_Patch), nameof(ManualMovementVelocity_Patch.Postfix), false)) patched++;
            else if (!EnableManualPhysicalMovementBoost.Value) Log.LogInfo("Experimental manual physical movement boost disabled.");

            if (EnableAutoMovementBoost.Value)
            {
                if (EnableAutoInternalClampPatch.Value && !RespectAntiCheatCap.Value)
                {
                    Log.LogInfo("Auto-tractor field boost skipped because the internal clamp patch is active.");
                }
                else if (PatchBoth(typeof(LocalPlayer), "Update", typeof(AutoTractorMovement_Patch), nameof(AutoTractorMovement_Patch.Prefix), nameof(AutoTractorMovement_Patch.Postfix), false)) patched++;

                if (DebugLog.Value &&
                    PatchPostfix(typeof(LocalPlayer), "Update", typeof(AutoTractorDiagnostics_Patch), nameof(AutoTractorDiagnostics_Patch.Postfix), false)) patched++;

                if (EnableAutoPhysicalMovementBoost.Value)
                    if (PatchPostfix(typeof(MilkCharacterController), "KinematicCharacterController_ICharacterController_UpdateVelocity", typeof(AutoKccVelocity_Patch), nameof(AutoKccVelocity_Patch.Postfix), false)) patched++;
            }
            else Log.LogInfo("Auto-tractor movement boost disabled.");

            if (EnableAutoStopBoost.Value)
            {
                if (PatchPostfix(typeof(LocalPlayer), "StartAutoTractor", typeof(AutoTractorStart_Patch), nameof(AutoTractorStart_Patch.Postfix), false)) patched++;
                if (PatchPostfix(typeof(LocalPlayer), "DidPerformWork", typeof(AutoTractorDidPerformWork_Patch), nameof(AutoTractorDidPerformWork_Patch.Postfix), false)) patched++;
                if (PatchPostfix(typeof(LocalPlayer), "ReDoAutoTractor", typeof(AutoTractorRedo_Patch), nameof(AutoTractorRedo_Patch.Postfix), false)) patched++;
            }
            else
            {
                Log.LogInfo("Experimental auto-tractor stop boost disabled.");
            }
            Log.LogInfo($"Harmony patches applied: {patched}.");
        }

        private bool PatchPostfix(Type targetType, string targetName, Type patchType, string postfixName, bool required)
        {
            try
            {
                MethodInfo? target = FindMethod(targetType, targetName);
                MethodInfo? postfix = AccessTools.Method(patchType, postfixName);
                if (target == null || postfix == null)
                {
                    string message = $"Patch target missing: {targetType.FullName}.{targetName} -> {patchType.Name}.{postfixName}";
                    if (required) Log.LogError(message);
                    else Log.LogWarning(message);
                    return false;
                }

                _harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                Log.LogInfo($"Patched {targetType.Name}.{target.Name} with {patchType.Name}.{postfixName}");
                return true;
            }
            catch (Exception e)
            {
                string message = $"Patch failed: {targetType.FullName}.{targetName}: {e}";
                if (required) Log.LogError(message);
                else Log.LogWarning(message);
                return false;
            }
        }

        private bool PatchPrefix(Type targetType, string targetName, Type patchType, string prefixName, bool required)
        {
            try
            {
                MethodInfo? target = FindMethod(targetType, targetName);
                MethodInfo? prefix = AccessTools.Method(patchType, prefixName);
                if (target == null || prefix == null)
                {
                    string message = $"Patch target missing: {targetType.FullName}.{targetName} -> {patchType.Name}.{prefixName}";
                    if (required) Log.LogError(message);
                    else Log.LogWarning(message);
                    return false;
                }

                _harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                Log.LogInfo($"Patched {targetType.Name}.{target.Name} with {patchType.Name}.{prefixName}");
                return true;
            }
            catch (Exception e)
            {
                string message = $"Patch failed: {targetType.FullName}.{targetName}: {e}";
                if (required) Log.LogError(message);
                else Log.LogWarning(message);
                return false;
            }
        }

        private bool PatchBoth(Type targetType, string targetName, Type patchType, string prefixName, string postfixName, bool required)
        {
            try
            {
                MethodInfo? target = FindMethod(targetType, targetName);
                MethodInfo? prefix = AccessTools.Method(patchType, prefixName);
                MethodInfo? postfix = AccessTools.Method(patchType, postfixName);
                if (target == null || prefix == null || postfix == null)
                {
                    string message = $"Patch target missing: {targetType.FullName}.{targetName} -> {patchType.Name}.{prefixName}/{postfixName}";
                    if (required) Log.LogError(message);
                    else Log.LogWarning(message);
                    return false;
                }

                _harmony.Patch(target, prefix: new HarmonyMethod(prefix), postfix: new HarmonyMethod(postfix));
                Log.LogInfo($"Patched {targetType.Name}.{target.Name} with {patchType.Name}.{prefixName}/{postfixName}");
                return true;
            }
            catch (Exception e)
            {
                string message = $"Patch failed: {targetType.FullName}.{targetName}: {e}";
                if (required) Log.LogError(message);
                else Log.LogWarning(message);
                return false;
            }
        }

        private static MethodInfo? FindMethod(Type targetType, string targetName)
        {
            MethodInfo? direct = AccessTools.Method(targetType, targetName);
            if (direct != null) return direct;

            string shortName = targetName.Contains(".")
                ? targetName.Substring(targetName.LastIndexOf('.') + 1)
                : targetName;

            foreach (MethodInfo method in AccessTools.GetDeclaredMethods(targetType))
            {
                if (method.Name == targetName || method.Name.EndsWith("." + shortName, StringComparison.Ordinal))
                    return method;
            }

            return null;
        }

        internal static float CurrentMultiplier()
        {
            return Enabled.Value ? ClampMultiplier(TractorSpeedMultiplier.Value) : 1.0f;
        }

        internal static bool ShouldBoostMovement(MilkCharacterController controller)
        {
            if (!Enabled.Value || controller == null) return false;
            try
            {
                Player player = controller.GetComponentInParent<Player>();
                if (player == null || player.IsRemote) return false;
                return player.UsingVehicle || player.State == Player.PlayerState.AutoTractor;
            }
            catch (Exception e)
            {
                if (DebugLog.Value) Log.LogWarning($"[move] Could not determine player vehicle state: {e.Message}");
                return false;
            }
        }

        internal static void ScaleHorizontalVelocity(ref Vector3 currentVelocity, float multiplier)
        {
            if (multiplier <= 1.0f) return;

            currentVelocity.x *= multiplier;
            currentVelocity.z *= multiplier;

            if (!RespectAntiCheatCap.Value) return;

            Vector2 horizontal = new Vector2(currentVelocity.x, currentVelocity.z);
            float speed = horizontal.magnitude;
            if (speed <= MovementSpeed_AntiCheatMax || speed <= 0.001f) return;

            float scale = MovementSpeed_AntiCheatMax / speed;
            currentVelocity.x *= scale;
            currentVelocity.z *= scale;
        }

        internal static void ApplyControllerMovementBoost(Player player, string source)
        {
            if (!Enabled.Value || !EnableMovementBoost.Value) return;

            try
            {
                if (player == null || player.IsRemote) return;
                if (!player.UsingVehicle && player.State != Player.PlayerState.AutoTractor) return;

                MilkCharacterController controller = player.Controller;
                if (controller == null) return;

                float before = controller.WalkingSpeed;
                float multiplier = CurrentMultiplier();
                if (multiplier <= 1.0f) return;

                float after = before * multiplier;
                if (RespectAntiCheatCap.Value && after > MovementSpeed_AntiCheatMax)
                    after = MovementSpeed_AntiCheatMax;

                controller.WalkingSpeed = after;

                if (DebugLog.Value)
                    Log.LogInfo($"[move] {source}: WalkingSpeed {before:F2} -> {after:F2}");
            }
            catch (Exception e)
            {
                if (DebugLog.Value) Log.LogWarning($"[move] Could not boost controller movement: {e.Message}");
            }
        }

        internal static void BoostManualVehicleMovementVelocity(MilkCharacterController controller, ref Vector3 velocity)
        {
            if (!Enabled.Value || !EnableMovementBoost.Value || controller == null) return;

            try
            {
                Player player = controller.GetComponentInParent<Player>();
                if (player == null || player.IsRemote || !player.UsingVehicle || player.State == Player.PlayerState.AutoTractor)
                    return;

                float before = new Vector2(velocity.x, velocity.z).magnitude;
                if (before <= 0.25f) return;

                float multiplier = CurrentMultiplier();
                if (multiplier <= 1.0f) return;

                float desired = before * multiplier;
                float cap = Math.Max(0f, ManualPhysicalSpeedCap.Value);
                if (RespectAntiCheatCap.Value)
                    desired = Math.Min(desired, MovementSpeed_AntiCheatMax);
                else if (cap > 0f)
                    desired = Math.Min(desired, cap);

                if (desired <= before + 0.001f) return;

                float scale = desired / before;
                velocity.x *= scale;
                velocity.z *= scale;

                if (DebugLog.Value && Time.realtimeSinceStartup - _lastManualDiagnosticsLog > 1f)
                {
                    _lastManualDiagnosticsLog = Time.realtimeSinceStartup;
                    float after = new Vector2(velocity.x, velocity.z).magnitude;
                    Log.LogInfo($"[manual-velocity] updateMovement {before:F2} -> {after:F2}, cap={cap:F2}");
                }
            }
            catch (Exception e)
            {
                if (DebugLog.Value) Log.LogWarning($"[manual-velocity] Could not boost manual movement: {e.Message}");
            }
        }

        internal static void BoostAutoTractorOverrideVelocity(MilkCharacterController controller, ref Vector3 velocity)
        {
            BoostAutoTractorVelocityVector(controller, ref velocity, "OverrideVelocity", "[auto-velocity]");
        }

        internal static void BoostAutoTractorKccVelocity(MilkCharacterController controller, ref Vector3 velocity)
        {
            BoostAutoTractorVelocityVector(controller, ref velocity, "UpdateVelocity", "[auto-kcc]");
        }

        private static void BoostAutoTractorVelocityVector(MilkCharacterController controller, ref Vector3 velocity, string source, string logPrefix)
        {
            if (!Enabled.Value || !EnableAutoMovementBoost.Value || controller == null) return;

            try
            {
                Player player = controller.GetComponentInParent<Player>();
                if (player == null || player.IsRemote || player.State != Player.PlayerState.AutoTractor) return;

                float multiplier = CurrentMultiplier();
                if (multiplier <= 1.0f) return;

                if (!RespectAntiCheatCap.Value && player is LocalPlayer localPlayer && localPlayer.limitTractorSpeed)
                    localPlayer.limitTractorSpeed = false;

                float before = new Vector2(velocity.x, velocity.z).magnitude;
                if (before <= 0.001f) return;

                float desired = before * multiplier;
                float cap = Math.Max(0f, AutoPhysicalSpeedCap.Value);
                if (RespectAntiCheatCap.Value)
                    desired = Math.Min(desired, MovementSpeed_AntiCheatMax);
                else if (cap > 0f)
                    desired = Math.Min(desired, cap);

                if (desired <= before + 0.001f) return;

                float scale = desired / before;
                velocity.x *= scale;
                velocity.z *= scale;
                float after = new Vector2(velocity.x, velocity.z).magnitude;

                if (DebugLog.Value && before > 0.001f && Time.realtimeSinceStartup - _lastAutoVelocityDebugLog > 1f)
                {
                    _lastAutoVelocityDebugLog = Time.realtimeSinceStartup;
                    Log.LogInfo($"{logPrefix} {source} {before:F2} -> {after:F2}");
                }
            }
            catch (Exception e)
            {
                if (DebugLog.Value) Log.LogWarning($"{logPrefix} Could not boost {source}: {e.Message}");
            }
        }

        internal static void ApplyAutoTractorMovementBoost(LocalPlayer player, string source)
        {
            if (!Enabled.Value || !EnableAutoMovementBoost.Value) return;
            if (player == null || player.IsRemote || player.State != Player.PlayerState.AutoTractor) return;

            float multiplier = CurrentMultiplier();
            if (multiplier <= 1.0f) return;

            try
            {
                _autoTractorSpeedProperty ??= AccessTools.Property(typeof(LocalPlayer), "autoTractorSpeed");
                _autoTractorSpeedLerpProperty ??= AccessTools.Property(typeof(LocalPlayer), "autoTractorSpeedLerp");
                if (_autoTractorSpeedProperty == null || _autoTractorSpeedLerpProperty == null)
                {
                    WarnAutoMovementFieldsOnce("auto speed properties not found");
                    return;
                }

                if (!RespectAntiCheatCap.Value && player.limitTractorSpeed)
                    player.limitTractorSpeed = false;

                float speed = Convert.ToSingle(_autoTractorSpeedProperty.GetValue(player) ?? 0f);
                float speedLerp = Convert.ToSingle(_autoTractorSpeedLerpProperty.GetValue(player) ?? 0f);
                int playerId = player.GetInstanceID();

                if (LastAdjustedAutoSpeeds.TryGetValue(playerId, out AutoSpeedSnapshot previous) &&
                    Approximately(speed, previous.Speed) &&
                    Approximately(speedLerp, previous.SpeedLerp))
                    return;

                float boostedSpeed = BoostAutoSpeedValue(speed, multiplier);
                float boostedSpeedLerp = BoostAutoSpeedLerpValue(speedLerp, multiplier, boostedSpeed);

                _autoTractorSpeedProperty.SetValue(player, boostedSpeed);
                _autoTractorSpeedLerpProperty.SetValue(player, boostedSpeedLerp);
                LastAdjustedAutoSpeeds[playerId] = new AutoSpeedSnapshot(boostedSpeed, boostedSpeedLerp);

                if (DebugLog.Value && Time.realtimeSinceStartup - _lastAutoMovementDebugLog > 1f)
                {
                    _lastAutoMovementDebugLog = Time.realtimeSinceStartup;
                    Log.LogInfo($"[auto-move] {source}: speed {speed:F2}->{boostedSpeed:F2}, lerp {speedLerp:F2}->{boostedSpeedLerp:F2}");
                }
            }
            catch (Exception e)
            {
                WarnAutoMovementFieldsOnce(e.Message);
            }
        }

        private static float BoostAutoSpeedValue(float value, float multiplier)
        {
            if (Math.Abs(value) <= 0.001f) return value;

            float boosted = value * multiplier;
            if (RespectAntiCheatCap.Value && Math.Abs(boosted) > MovementSpeed_AntiCheatMax)
                boosted = Math.Sign(boosted) * MovementSpeed_AntiCheatMax;
            return boosted;
        }

        private static float BoostAutoSpeedLerpValue(float value, float multiplier, float boostedSpeed)
        {
            if (Math.Abs(value) <= 0.001f) return value;

            float boosted = value * multiplier;
            float maxAbs = RespectAntiCheatCap.Value
                ? MovementSpeed_AntiCheatMax
                : Math.Max(Math.Abs(boostedSpeed) * AutoTractorLerpTargetRatio, MovementSpeed_AntiCheatMax);

            if (Math.Abs(boosted) > maxAbs)
                boosted = Math.Sign(boosted) * maxAbs;
            return boosted;
        }

        private static bool Approximately(float a, float b)
        {
            return Math.Abs(a - b) < 0.0001f;
        }

        private static void WarnAutoMovementFieldsOnce(string reason)
        {
            if (_warnedAutoMovementFields) return;
            _warnedAutoMovementFields = true;
            Log.LogWarning($"[auto-move] Could not boost auto-tractor movement: {reason}");
        }

        internal static void LogAutoTractorDiagnostics(LocalPlayer player)
        {
            if (!DebugLog.Value || player == null || player.IsRemote || player.State != Player.PlayerState.AutoTractor)
                return;
            if (Time.realtimeSinceStartup - _lastAutoDiagnosticsLog < 1f)
                return;

            try
            {
                _autoTractorSpeedProperty ??= AccessTools.Property(typeof(LocalPlayer), "autoTractorSpeed");
                _autoTractorSpeedLerpProperty ??= AccessTools.Property(typeof(LocalPlayer), "autoTractorSpeedLerp");
                float speed = _autoTractorSpeedProperty == null
                    ? 0f
                    : Convert.ToSingle(_autoTractorSpeedProperty.GetValue(player) ?? 0f);
                float speedLerp = _autoTractorSpeedLerpProperty == null
                    ? 0f
                    : Convert.ToSingle(_autoTractorSpeedLerpProperty.GetValue(player) ?? 0f);

                Vector3 overrideVelocity = player.Controller == null ? Vector3.zero : player.Controller.OverrideVelocity;
                float horizontal = new Vector2(overrideVelocity.x, overrideVelocity.z).magnitude;

                _lastAutoDiagnosticsLog = Time.realtimeSinceStartup;
                Log.LogInfo($"[auto-diag] speed={speed:F2}, speedLerp={speedLerp:F2}, overrideVelocity={horizontal:F2}, " +
                            $"internalCap={AutoInternalSpeedCap.Value:F2}, intervalFloor={AutoInternalWorkIntervalFloor.Value:F3}");
            }
            catch (Exception e)
            {
                if (Time.realtimeSinceStartup - _lastAutoDiagnosticsLog > 5f)
                {
                    _lastAutoDiagnosticsLog = Time.realtimeSinceStartup;
                    Log.LogWarning($"[auto-diag] Could not read auto tractor diagnostics: {e.Message}");
                }
            }
        }

        internal static void LogManualTractorDiagnostics(LocalPlayer player)
        {
            if (!DebugLog.Value || player == null || player.IsRemote || !player.UsingVehicle || player.State == Player.PlayerState.AutoTractor)
                return;
            if (Time.realtimeSinceStartup - _lastManualDiagnosticsLog < 1f)
                return;

            try
            {
                MilkCharacterController controller = player.Controller;
                if (controller == null) return;

                _controllerTargetSpeedField ??= AccessTools.Field(typeof(MilkCharacterController), "targetSpeed");
                _controllerTargetSpeedLerpField ??= AccessTools.Field(typeof(MilkCharacterController), "targetSpeedLerp");
                float targetSpeed = _controllerTargetSpeedField == null
                    ? 0f
                    : Convert.ToSingle(_controllerTargetSpeedField.GetValue(controller) ?? 0f);
                float targetSpeedLerp = _controllerTargetSpeedLerpField == null
                    ? 0f
                    : Convert.ToSingle(_controllerTargetSpeedLerpField.GetValue(controller) ?? 0f);

                Vector3 currentVelocity = controller.CurrentVelocity;
                Vector3 walkVelocity = controller.WalkVelocity;
                float currentHorizontal = new Vector2(currentVelocity.x, currentVelocity.z).magnitude;
                float walkHorizontal = new Vector2(walkVelocity.x, walkVelocity.z).magnitude;

                _lastManualDiagnosticsLog = Time.realtimeSinceStartup;
                Log.LogInfo($"[manual-diag] walking={controller.WalkingSpeed:F2}, target={targetSpeed:F2}, targetLerp={targetSpeedLerp:F2}, " +
                            $"walkVelocity={walkHorizontal:F2}, currentVelocity={currentHorizontal:F2}");
            }
            catch (Exception e)
            {
                if (Time.realtimeSinceStartup - _lastManualDiagnosticsLog > 5f)
                {
                    _lastManualDiagnosticsLog = Time.realtimeSinceStartup;
                    Log.LogWarning($"[manual-diag] Could not read manual tractor diagnostics: {e.Message}");
                }
            }
        }

        internal static void TryShortenAutoTractorStop(LocalPlayer player, string source)
        {
            if (!Enabled.Value || RespectAntiCheatCap.Value) return;

            float multiplier = CurrentMultiplier();
            if (multiplier <= 1.0f) return;

            try
            {
                _autoTractorStartTimeProperty ??= AccessTools.Property(typeof(LocalPlayer), "autoTractorStartTime");
                if (_autoTractorStartTimeProperty == null)
                {
                    WarnAutoTractorStartTimeOnce("property not found");
                    return;
                }

                object? raw = _autoTractorStartTimeProperty.GetValue(player);
                if (raw == null) return;

                double currentStart = Convert.ToDouble(raw);
                int playerId = player.GetInstanceID();
                if (LastAdjustedAutoStarts.TryGetValue(playerId, out double previousAdjusted) &&
                    Math.Abs(currentStart - previousAdjusted) < 0.0001)
                    return;

                double savedWait = AutoTractorMinimumStopTime - (AutoTractorMinimumStopTime / multiplier);
                double adjustedStart = currentStart - savedWait;
                _autoTractorStartTimeProperty.SetValue(player, adjustedStart);
                LastAdjustedAutoStarts[playerId] = adjustedStart;

                if (DebugLog.Value)
                    Log.LogInfo($"[auto] {source}: autoTractorStartTime {currentStart:F3} -> {adjustedStart:F3}");
            }
            catch (Exception e)
            {
                WarnAutoTractorStartTimeOnce(e.Message);
            }
        }

        private static void WarnAutoTractorStartTimeOnce(string reason)
        {
            if (_warnedAutoTractorStartTime) return;
            _warnedAutoTractorStartTime = true;
            Log.LogWarning($"[auto] Could not shorten auto-tractor stop time: {reason}");
        }

        private readonly struct AutoSpeedSnapshot
        {
            internal readonly float Speed;
            internal readonly float SpeedLerp;

            internal AutoSpeedSnapshot(float speed, float speedLerp)
            {
                Speed = speed;
                SpeedLerp = speedLerp;
            }
        }
    }

    public class HotkeyBehaviour : MonoBehaviour
    {
        public HotkeyBehaviour(System.IntPtr ptr) : base(ptr) { }

        private float _popupUntil;
        private string _popupText = "";

        private void Update()
        {
            if (Input.GetKeyDown(Plugin.ToggleKey.Value))
            {
                bool now = !Plugin.Enabled.Value;
                Plugin.Enabled.Value = now;
                Plugin.ApplyWorkThrottleBypass();   // keep throttle state in sync with on/off
                Popup(now ? "Tractor Boost: ON  (x" + Plugin.TractorSpeedMultiplier.Value + ")"
                          : "Tractor Boost: OFF");
            }
            if (Input.GetKeyDown(Plugin.SpeedUpKey.Value))   AdjustMultiplier(+Plugin.MultiplierStep.Value);
            if (Input.GetKeyDown(Plugin.SpeedDownKey.Value)) AdjustMultiplier(-Plugin.MultiplierStep.Value);
        }

        private void AdjustMultiplier(float delta)
        {
            float v = Plugin.ClampMultiplier(Plugin.TractorSpeedMultiplier.Value + delta);
            Plugin.TractorSpeedMultiplier.Value = v;
            string note = !Plugin.Enabled.Value ? "  (boost OFF — press " + Plugin.ToggleKey.Value + ")"
                        : Plugin.RespectAntiCheatCap.Value ? "  (cap 3.125 — set RespectAntiCheatCap=false to exceed)"
                        : "";
            Popup("Tractor Speed: x" + v + note);
        }

        private void Popup(string text)
        {
            _popupText = text;
            _popupUntil = Time.realtimeSinceStartup + 2f;
            Plugin.Log.LogInfo(text);
        }

        private void OnGUI()
        {
            if (!Plugin.ShowTogglePopup.Value) return;
            if (Time.realtimeSinceStartup > _popupUntil) return;
            var style = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold };
            style.normal.textColor = Color.black;
            GUI.Label(new Rect(22, 22, 760, 40), _popupText, style);
            style.normal.textColor = Color.white;
            GUI.Label(new Rect(20, 20, 760, 40), _popupText, style);
        }
    }

    // ---- Tractor MOVE/WORK speed: higher = faster ----------------------------
    internal static class TractorWorkSpeed_Patch
    {
        static int _calls;
        static float _lastLog = -999f;

        internal static void Postfix(ref float __result)
        {
            float before = __result;
            if (Plugin.Enabled.Value)
            {
                __result *= Plugin.CurrentMultiplier();
                if (Plugin.RespectAntiCheatCap.Value && __result > Plugin.TractorWorkSpeed_Max)
                    __result = Plugin.TractorWorkSpeed_Max;
            }
            _calls++;
            if (Plugin.DebugLog.Value && Time.realtimeSinceStartup - _lastLog > 1f)
            {
                _lastLog = Time.realtimeSinceStartup;
                Plugin.Log.LogInfo($"[dbg] TractorWorkSpeed #{_calls} en={Plugin.Enabled.Value} " +
                                   $"x{Plugin.TractorSpeedMultiplier.Value} {before:F3} -> {__result:F3}");
            }
        }
    }

    // ---- Tractor WORK INTERVAL: lower = faster (divide by the multiplier) -----
    internal static class TractorWorkInterval_Patch
    {
        static int _calls;
        static float _lastLog = -999f;

        internal static void Postfix(ref float __result)
        {
            float before = __result;
            if (Plugin.Enabled.Value)
            {
                var m = Plugin.CurrentMultiplier();
                if (m > 0f) __result /= m;
                if (Plugin.RespectAntiCheatCap.Value && __result < Plugin.TractorWorkInterval_MinLimit)
                    __result = Plugin.TractorWorkInterval_MinLimit;
            }
            _calls++;
            if (Plugin.DebugLog.Value && Time.realtimeSinceStartup - _lastLog > 1f)
            {
                _lastLog = Time.realtimeSinceStartup;
                Plugin.Log.LogInfo($"[dbg] TractorWorkInterval #{_calls} en={Plugin.Enabled.Value} " +
                                   $"x{Plugin.TractorSpeedMultiplier.Value} {before:F3} -> {__result:F3}");
            }
        }
    }

    internal static class WorkThrottle_Patch
    {
        static float _lastLog = -999f;

        internal static void Postfix(ref bool __result)
        {
            bool before = __result;
            if (Plugin.Enabled.Value && Plugin.BypassWorkThrottle.Value && !Plugin.RespectAntiCheatCap.Value)
                __result = false;

            if (Plugin.DebugLog.Value && before && !__result && Time.realtimeSinceStartup - _lastLog > 1f)
            {
                _lastLog = Time.realtimeSinceStartup;
                Plugin.Log.LogInfo("[throttle] CheckWorkThrottle bypassed.");
            }
        }
    }

    // ---- MOVEMENT speed: scale local tractor velocity only -----------------------
    internal static class CharacterControllerSpeed_Patch
    {
        internal static void Postfix(LocalPlayer __instance)
        {
            Plugin.ApplyControllerMovementBoost(__instance, nameof(CharacterControllerSpeed_Patch));
        }
    }

    internal static class ManualMovementVelocity_Patch
    {
        internal static void Postfix(MilkCharacterController __instance, ref Vector3 velocity)
        {
            Plugin.BoostManualVehicleMovementVelocity(__instance, ref velocity);
        }
    }

    internal static class AutoTractorMovement_Patch
    {
        internal static void Prefix(LocalPlayer __instance)
        {
            Plugin.ApplyAutoTractorMovementBoost(__instance, nameof(Prefix));
        }

        internal static void Postfix(LocalPlayer __instance)
        {
            Plugin.ApplyAutoTractorMovementBoost(__instance, nameof(Postfix));
        }
    }

    internal static class AutoOverrideVelocity_Patch
    {
        internal static void Prefix(MilkCharacterController __instance, ref Vector3 __0)
        {
            Plugin.BoostAutoTractorOverrideVelocity(__instance, ref __0);
        }
    }

    internal static class AutoKccVelocity_Patch
    {
        internal static void Postfix(MilkCharacterController __instance, ref Vector3 currentVelocity)
        {
            Plugin.BoostAutoTractorKccVelocity(__instance, ref currentVelocity);
        }
    }

    internal static class AutoTractorDiagnostics_Patch
    {
        internal static void Postfix(LocalPlayer __instance)
        {
            Plugin.LogAutoTractorDiagnostics(__instance);
            Plugin.LogManualTractorDiagnostics(__instance);
        }
    }

    // Kept unused on purpose. The low-level velocity hooks can break movement on FT2
    // IL2CPP builds, so movement boost now uses CharacterControllerSpeed_Patch instead.
    internal static class MoveVelocity_Patch
    {
        static int _calls;
        static float _lastLog = -999f;

        internal static void Postfix(MilkCharacterController __instance, ref Vector3 currentVelocity)
        {
            float before = new Vector2(currentVelocity.x, currentVelocity.z).magnitude;
            if (Plugin.ShouldBoostMovement(__instance))
            {
                Plugin.ScaleHorizontalVelocity(ref currentVelocity, Plugin.CurrentMultiplier());
            }
            _calls++;
            if (Plugin.DebugLog.Value && Time.realtimeSinceStartup - _lastLog > 1f)
            {
                _lastLog = Time.realtimeSinceStartup;
                float after = new Vector2(currentVelocity.x, currentVelocity.z).magnitude;
                Plugin.Log.LogInfo($"[dbg] UpdateVelocity #{_calls} en={Plugin.Enabled.Value} " +
                                   $"x{Plugin.TractorSpeedMultiplier.Value} horizSpeed {before:F2} -> {after:F2}");
            }
        }
    }

    internal static class MoveMovementFallback_Patch
    {
        static int _calls;
        static float _lastLog = -999f;

        internal static void Postfix(MilkCharacterController __instance, ref Vector3 velocity)
        {
            float before = new Vector2(velocity.x, velocity.z).magnitude;
            if (Plugin.ShouldBoostMovement(__instance))
            {
                Plugin.ScaleHorizontalVelocity(ref velocity, Plugin.CurrentMultiplier());
            }
            _calls++;
            if (Plugin.DebugLog.Value && Time.realtimeSinceStartup - _lastLog > 1f)
            {
                _lastLog = Time.realtimeSinceStartup;
                float after = new Vector2(velocity.x, velocity.z).magnitude;
                Plugin.Log.LogInfo($"[dbg] updateMovement #{_calls} en={Plugin.Enabled.Value} " +
                                   $"x{Plugin.TractorSpeedMultiplier.Value} horizSpeed {before:F2} -> {after:F2}");
            }
        }
    }

    internal static class AutoTractorStart_Patch
    {
        internal static void Postfix(LocalPlayer __instance)
        {
            Plugin.TryShortenAutoTractorStop(__instance, nameof(AutoTractorStart_Patch));
        }
    }

    internal static class AutoTractorDidPerformWork_Patch
    {
        internal static void Postfix(LocalPlayer __instance, bool __result, WorkFlags usingVehicle)
        {
            if (!__result) return;
            if ((usingVehicle & WorkFlags.IsAutoTractor) != WorkFlags.IsAutoTractor &&
                __instance.State != Player.PlayerState.AutoTractor)
                return;

            Plugin.TryShortenAutoTractorStop(__instance, nameof(AutoTractorDidPerformWork_Patch));
        }
    }

    internal static class AutoTractorRedo_Patch
    {
        internal static void Postfix(LocalPlayer __instance)
        {
            Plugin.TryShortenAutoTractorStop(__instance, nameof(AutoTractorRedo_Patch));
        }
    }
}
