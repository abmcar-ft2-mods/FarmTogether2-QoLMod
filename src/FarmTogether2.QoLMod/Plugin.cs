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
//   * Three independent multipliers — WalkSpeedMultiplier / ManualTractorMultiplier /
//     AutoTractorMultiplier — each clamped to 1..10. Manual & auto scale movement AND work
//     rate; walk scales on-foot movement. Hotkeys adjust the one for your current mode.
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
        internal static ConfigEntry<float>   WalkSpeedMultiplier = null!;
        internal static ConfigEntry<float>   ManualTractorMultiplier = null!;
        internal static ConfigEntry<float>   AutoTractorMultiplier = null!;
        internal static ConfigEntry<float>   MaxMovementSpeedCap = null!;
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
        internal const float MovementSpeed_AntiCheatMax   = 7.7f;   // vanilla MaxAbsolutePlayerSpeed
        internal const float MaxMovementSpeedCap_Max      = 16.0f;  // KCC gets jittery much above this
        internal const float AutoInternalSpeedCap_Max     = 10.0f;
        internal const float AutoTractorMinimumStopTime   = 0.5f;
        internal const float AutoTractorLerpTargetRatio   = 3.0f;
        internal const float AutoInternalSpeedCap_Default = 3.125f;
        internal const float AutoInternalWorkIntervalFloor_Default = 0.176f;

        // RVAs of two inlined float constants in LocalPlayer.Update's auto-tractor clamp,
        // living in GameAssembly.dll's .rdata (floor at the lower addr, cap at +4). They SHIFT on
        // every game update — re-find with `python scripts/find-rva.py` (0.176 is globally unique,
        // so the [0.176|3.125] pair pins both). Updated for the 2026-06-15 build (was
        // 0x1A49614/0x1A49618; +0x1000 shift). The PatchFloat sanity-guard skips if these go stale.
        private const int GameAssembly_AutoWorkIntervalFloor_Rva = 0x1A4C624;
        private const int GameAssembly_AutoSpeedCap_Rva = 0x1A4C628;
        // MaxAbsolutePlayerSpeed=7.7 in .rdata, globally unique. Re-find via scripts/find-rva.py after a game update.
        private const int GameAssembly_MaxAbsoluteSpeed_Rva = 0x1A4BDBC;
        private const uint PageExecuteReadWrite = 0x40;
        private enum PatchFloatResult { Failed, AlreadyPatched, Ready, Patched }

        // Hotkey adjust range. Upper bound is generous now that the cap is opt-in.
        internal const float MinMultiplier = 1.0f;
        internal const float MaxMultiplier = 10.0f;

        private readonly Harmony _harmony = new Harmony(MyPluginInfo.PLUGIN_GUID);
        private static readonly Dictionary<int, double> LastAdjustedAutoStarts = new Dictionary<int, double>();
        private static readonly Dictionary<int, AutoSpeedSnapshot> LastAdjustedAutoSpeeds = new Dictionary<int, AutoSpeedSnapshot>();
        private static NumericMember? _autoTractorStartTimeMember;
        private static NumericMember? _autoTractorSpeedMember;
        private static NumericMember? _autoTractorSpeedLerpMember;
        private static bool _autoInternalClampPatchActive;
        private static bool _warnedAutoTractorStartTime;
        private static bool _warnedAutoMovementFields;
        private static float _lastAutoMovementDebugLog = -999f;
        private static float _lastAutoVelocityDebugLog = -999f;
        private static float _lastAutoDiagnosticsLog = -999f;
        private static float _lastManualDiagnosticsLog = -999f;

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
            WalkSpeedMultiplier = Config.Bind("Speed", "WalkSpeedMultiplier", 2.0f,
                $"On-foot walking speed multiplier (vanilla walk speed is 3). " +
                $"Adjustable in-game with SpeedUp/SpeedDown while on foot (clamped to {MinMultiplier}..{MaxMultiplier}).");
            ManualTractorMultiplier = Config.Bind("Speed", "ManualTractorMultiplier", 3.0f,
                $"Manually-driven tractor multiplier: scales BOTH driving speed and work rate " +
                $"(plow/seed/water/harvest; work interval is divided by the same value). " +
                $"Adjustable in-game while driving a tractor (clamped to {MinMultiplier}..{MaxMultiplier}).");
            AutoTractorMultiplier = Config.Bind("Speed", "AutoTractorMultiplier", 4.0f,
                $"Auto-tractor multiplier: scales auto driving speed, work rate and auto-continue waits. " +
                $"Adjustable in-game while in auto mode (clamped to {MinMultiplier}..{MaxMultiplier}).");
            MaxMovementSpeedCap = Config.Bind("Speed", "MaxMovementSpeedCap", 12.0f,
                $"Solo only (RespectAntiCheatCap=false): raises the game's HARD movement cap " +
                $"(vanilla MaxAbsolutePlayerSpeed={MovementSpeed_AntiCheatMax}) so WALKING and the MANUAL tractor can exceed {MovementSpeed_AntiCheatMax}. " +
                $"Patched into GameAssembly.dll. This is a PHYSICS ceiling, not a free multiplier: effective speed is " +
                $"base*multiplier capped here (tractor base 5.5, walk 3), and the controller gets jittery well above ~12 " +
                $"(clamped to {MaxMovementSpeedCap_Max}; lower it if movement stutters). Auto-tractor uses a separate path and is unaffected.");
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

            WalkSpeedMultiplier.Value = ClampMultiplier(WalkSpeedMultiplier.Value);
            ManualTractorMultiplier.Value = ClampMultiplier(ManualTractorMultiplier.Value);
            AutoTractorMultiplier.Value = ClampMultiplier(AutoTractorMultiplier.Value);
            MaxMovementSpeedCap.Value = Clamp(MaxMovementSpeedCap.Value, MovementSpeed_AntiCheatMax, MaxMovementSpeedCap_Max);

            Log.LogInfo($"Plugin {MyPluginInfo.PLUGIN_NAME} v{MyPluginInfo.PLUGIN_VERSION} " +
                        $"({MyPluginInfo.PLUGIN_GUID}) is loaded!");

            _autoInternalClampPatchActive = ApplyAutoInternalClampPatch();

            ApplyMovementSpeedCapPatch();

            PatchGameplay();

            ApplyWorkThrottleBypass();

            Log.LogInfo($"Patches applied. walk x{WalkSpeedMultiplier.Value}, manual x{ManualTractorMultiplier.Value}, auto x{AutoTractorMultiplier.Value}, " +
                        $"clamp={(RespectAntiCheatCap.Value ? "ON" : "OFF")}, " +
                        $"throttleBypass={BypassWorkThrottle.Value}, " +
                        $"autoPhysics={(EnableAutoPhysicalMovementBoost.Value ? AutoPhysicalSpeedCap.Value.ToString("F1") : "OFF")}, " +
                        $"autoInternal={(EnableAutoInternalClampPatch.Value && !RespectAntiCheatCap.Value ? $"{AutoInternalSpeedCap.Value:F2}/{AutoInternalWorkIntervalFloor.Value:F3}" : "OFF")}, " +
                        $"moveCap={(RespectAntiCheatCap.Value ? MovementSpeed_AntiCheatMax.ToString("F1") : MaxMovementSpeedCap.Value.ToString("F1"))}. " +
                        $"Keys: Toggle={ToggleKey.Value}, Up={SpeedUpKey.Value}, Down={SpeedDownKey.Value}. " +
                        $"Currently {(Enabled.Value ? "ON" : "OFF")}.");

            AddComponent<HotkeyBehaviour>();
        }

        // Player.SkipWorkThrottle is a public static bool (global namespace, dump.cs ~22503).
        // Shared with FarmhandSpeedMod through AppDomain data so one mod cannot lower the
        // global flag while another enabled mod still needs the bypass.
        internal static void ApplyWorkThrottleBypass()
        {
            // SkipWorkThrottle is the GAME's real bypass lever (disasm 0x74CDE0:
            // SkipWorkThrottle!=0 => CheckWorkThrottle returns TRUE = do-work). It must still
            // be lowerable when every owner turns off, hence the shared owner map instead of
            // per-mod blind writes.
            bool want = BypassWorkThrottle.Value && Enabled.Value && !RespectAntiCheatCap.Value;
            SharedWorkThrottleBypass.SetOwner(MyPluginInfo.PLUGIN_GUID, want, Log);
        }

        private static class SharedWorkThrottleBypass
        {
            private const string OwnersKey = "FarmTogether2.Mods.SkipWorkThrottleOwners";

            internal static void SetOwner(string owner, bool want, ManualLogSource log)
            {
                try
                {
                    Dictionary<string, bool> owners = GetOwners();
                    lock (owners)
                    {
                        if (want) owners[owner] = true;
                        else owners.Remove(owner);

                        bool sharedWant = owners.Count > 0;
                        Player.SkipWorkThrottle = sharedWant;
                        log.LogInfo($"[throttle] owner={owner} want={want}, Player.SkipWorkThrottle={Player.SkipWorkThrottle}, owners={owners.Count}");
                    }
                }
                catch (Exception e)
                {
                    log.LogWarning($"[throttle] Could not set Player.SkipWorkThrottle: {e.Message}");
                }
            }

            private static Dictionary<string, bool> GetOwners()
            {
                object? existing = AppDomain.CurrentDomain.GetData(OwnersKey);
                if (existing is Dictionary<string, bool> owners) return owners;

                owners = new Dictionary<string, bool>(StringComparer.Ordinal);
                AppDomain.CurrentDomain.SetData(OwnersKey, owners);
                return owners;
            }
        }

        internal static bool ApplyAutoInternalClampPatch()
        {
            _autoInternalClampPatchActive = false;

            if (!EnableAutoInternalClampPatch.Value)
            {
                Log.LogInfo("[auto-internal] LocalPlayer.Update clamp patch disabled.");
                return false;
            }

            if (RespectAntiCheatCap.Value)
            {
                Log.LogInfo("[auto-internal] LocalPlayer.Update clamp patch skipped because RespectAntiCheatCap is true.");
                return false;
            }

            try
            {
                IntPtr gameAssembly = FindModuleBase("GameAssembly.dll");
                if (gameAssembly == IntPtr.Zero)
                {
                    Log.LogWarning("[auto-internal] GameAssembly.dll module not found.");
                    return false;
                }

                float speedCap = Clamp(AutoInternalSpeedCap.Value, AutoInternalSpeedCap_Default, AutoInternalSpeedCap_Max);
                float intervalFloor = Clamp(AutoInternalWorkIntervalFloor.Value, 0.001f, AutoInternalWorkIntervalFloor_Default);

                PatchFloatResult speedCheck = CheckFloatPatch(gameAssembly, GameAssembly_AutoSpeedCap_Rva, speedCap,
                    AutoInternalSpeedCap_Default, "auto speed cap", "auto-internal", out _);
                PatchFloatResult intervalCheck = CheckFloatPatch(gameAssembly, GameAssembly_AutoWorkIntervalFloor_Rva, intervalFloor,
                    AutoInternalWorkIntervalFloor_Default, "auto work interval floor", "auto-internal", out _);

                if (speedCheck == PatchFloatResult.Failed || intervalCheck == PatchFloatResult.Failed)
                {
                    Log.LogWarning("[auto-internal] Raw clamp patch preflight failed; no auto clamp bytes were written.");
                    return false;
                }

                PatchFloatResult speedResult = speedCheck == PatchFloatResult.AlreadyPatched
                    ? PatchFloatResult.AlreadyPatched
                    : PatchFloat(gameAssembly, GameAssembly_AutoSpeedCap_Rva, speedCap,
                        AutoInternalSpeedCap_Default, "auto speed cap", "auto-internal");
                PatchFloatResult intervalResult = intervalCheck == PatchFloatResult.AlreadyPatched
                    ? PatchFloatResult.AlreadyPatched
                    : PatchFloat(gameAssembly, GameAssembly_AutoWorkIntervalFloor_Rva, intervalFloor,
                        AutoInternalWorkIntervalFloor_Default, "auto work interval floor", "auto-internal");

                bool active = IsFloatPatchActive(speedResult) && IsFloatPatchActive(intervalResult);
                _autoInternalClampPatchActive = active;
                if (!active)
                    Log.LogWarning("[auto-internal] Raw clamp patch incomplete; keeping the Harmony auto-tractor field boost as fallback.");
                return active;
            }
            catch (Exception e)
            {
                Log.LogWarning($"[auto-internal] Could not patch LocalPlayer.Update clamps: {e}");
                return false;
            }
        }

        // Solo only: raise the game's hard movement cap (vanilla MaxAbsolutePlayerSpeed = 7.7) so walking
        // and the MANUAL tractor can exceed 7.7. Same raw-RVA-patch approach as the auto clamp, with the
        // same sanity guard (skips if the constant moved due to a game update — re-find via find-rva.py).
        internal static void ApplyMovementSpeedCapPatch()
        {
            if (RespectAntiCheatCap.Value)
            {
                Log.LogInfo("[move-cap] skipped because RespectAntiCheatCap is true.");
                return;
            }

            float cap = Clamp(MaxMovementSpeedCap.Value, MovementSpeed_AntiCheatMax, MaxMovementSpeedCap_Max);
            if (cap <= MovementSpeed_AntiCheatMax + 0.001f)
            {
                Log.LogInfo($"[move-cap] cap {cap:F2} is not above vanilla {MovementSpeed_AntiCheatMax}; leaving the game limit untouched.");
                return;
            }

            try
            {
                IntPtr gameAssembly = FindModuleBase("GameAssembly.dll");
                if (gameAssembly == IntPtr.Zero)
                {
                    Log.LogWarning("[move-cap] GameAssembly.dll module not found.");
                    return;
                }

                PatchFloat(gameAssembly, GameAssembly_MaxAbsoluteSpeed_Rva, cap,
                    MovementSpeed_AntiCheatMax, "max player speed (MaxAbsolutePlayerSpeed)", "move-cap");
            }
            catch (Exception e)
            {
                Log.LogWarning($"[move-cap] Could not patch MaxAbsolutePlayerSpeed: {e}");
            }
        }

        private static float Clamp(float value, float min, float max)
        {
            if (float.IsNaN(value)) return min;
            if (float.IsNegativeInfinity(value)) return min;
            if (float.IsPositiveInfinity(value)) return max;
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

        private static bool IsFloatPatchActive(PatchFloatResult result)
        {
            return result == PatchFloatResult.AlreadyPatched || result == PatchFloatResult.Patched;
        }

        private static PatchFloatResult CheckFloatPatch(IntPtr moduleBase, int rva, float replacement, float expectedOriginal,
                                                        string label, string logPrefix, out float current)
        {
            IntPtr address = IntPtr.Add(moduleBase, rva);
            byte[] currentBytes = new byte[sizeof(float)];
            Marshal.Copy(address, currentBytes, 0, currentBytes.Length);
            current = BitConverter.ToSingle(currentBytes, 0);

            if (Math.Abs(current - replacement) < 0.000001f)
            {
                Log.LogInfo($"[{logPrefix}] {label} already patched at RVA 0x{rva:X}: {current:F6}");
                return PatchFloatResult.AlreadyPatched;
            }

            if (Math.Abs(current - expectedOriginal) > 0.001f)
            {
                // SANITY GUARD: the expected vanilla constant is NOT at this RVA. This means the
                // hardcoded offset no longer matches the live GameAssembly.dll — almost always
                // because the game was updated (the binary layout shifted). Writing here would
                // corrupt unrelated bytes (code/data) and hard-crash the game shortly after startup.
                // ABORT this patch instead of writing blind. Re-dump the updated binary and refresh
                // GameAssembly_Auto*_Rva to restore this feature. (Was previously "patching anyway",
                // which corrupted the 2026-06-15 update build and crashed it on launch.)
                Log.LogWarning($"[{logPrefix}] {label} at RVA 0x{rva:X} expected {expectedOriginal:F6} but found {current:F6}; " +
                               $"binary layout changed (likely a game update) — SKIPPING this raw patch to avoid memory corruption. " +
                               $"Re-dump the game and update the RVA to re-enable.");
                return PatchFloatResult.Failed;
            }

            return PatchFloatResult.Ready;
        }

        private static PatchFloatResult PatchFloat(IntPtr moduleBase, int rva, float replacement, float expectedOriginal, string label, string logPrefix)
        {
            PatchFloatResult check = CheckFloatPatch(moduleBase, rva, replacement, expectedOriginal, label, logPrefix, out float current);
            if (check != PatchFloatResult.Ready) return check;

            IntPtr address = IntPtr.Add(moduleBase, rva);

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

            Log.LogInfo($"[{logPrefix}] Patched {label} at RVA 0x{rva:X}: {current:F6} -> {replacement:F6}");
            return PatchFloatResult.Patched;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

        internal static float ClampMultiplier(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) v = MinMultiplier;
            if (v < MinMultiplier) v = MinMultiplier;
            if (v > MaxMultiplier) v = MaxMultiplier;
            return Mathf.Round(v * 100f) / 100f;
        }

        private void PatchGameplay()
        {
            int patched = 0;
            // Always-on, cheap: record the local player's state every frame so the static
            // work-speed patches and the hotkeys can tell walk / manual / auto apart.
            if (PatchPostfix(typeof(LocalPlayer), "Update", typeof(LocalPlayerStateCache_Patch), nameof(LocalPlayerStateCache_Patch.Postfix), false)) patched++;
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
                if (_autoInternalClampPatchActive)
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

        internal enum SpeedMode { Walk, ManualTractor, AutoTractor }

        // Updated every frame from LocalPlayer.Update (LocalPlayerStateCache_Patch) so the
        // static work-speed patches and the hotkeys can tell the three modes apart.
        // Game logic + Harmony patches all run on the Unity main thread, so plain statics are fine.
        private static bool _localPlayerUsingVehicle;
        // Auto-vs-manual is ambiguous during work-gesture frames (State becomes Working/WorkGesture*
        // for BOTH manual and auto tractors). So we latch "in an auto session" on the AutoTractor
        // state and HOLD it through work frames, clearing only on a clearly-not-auto frame (on foot,
        // or in a vehicle but not mid-work = driving manually). This keeps auto WORK on
        // AutoTractorMultiplier even if the game briefly leaves State==AutoTractor while applying a tile.
        private static bool _localAutoTractor;

        private static bool IsWorkGestureState(Player.PlayerState s)
        {
            return s == Player.PlayerState.Working
                || s == Player.PlayerState.WorkGestureStart
                || s == Player.PlayerState.WorkGesture
                || s == Player.PlayerState.WorkGestureEnd;
        }

        // Every-frame postfix on LocalPlayer.Update. Wrapped in try/catch like the other helpers
        // because IL2CPP interop property reads can throw on teardown/scene-transition frames.
        internal static void CacheLocalPlayerState(LocalPlayer player)
        {
            try
            {
                if (player == null || player.IsRemote) return;

                Player.PlayerState state = player.State;
                bool usingVehicle = player.UsingVehicle;
                _localPlayerUsingVehicle = usingVehicle;

                if (state == Player.PlayerState.AutoTractor)
                    _localAutoTractor = true;
                else if (!usingVehicle || !IsWorkGestureState(state))
                    _localAutoTractor = false;
            }
            catch (Exception e)
            {
                if (DebugLog.Value) Log.LogWarning($"[state-cache] Could not read local player state: {e.Message}");
            }
        }

        internal static SpeedMode CurrentMode()
        {
            if (_localAutoTractor) return SpeedMode.AutoTractor;
            if (_localPlayerUsingVehicle) return SpeedMode.ManualTractor;
            return SpeedMode.Walk;
        }

        internal static ConfigEntry<float> MultiplierEntryFor(SpeedMode mode)
        {
            switch (mode)
            {
                case SpeedMode.AutoTractor:   return AutoTractorMultiplier;
                case SpeedMode.ManualTractor: return ManualTractorMultiplier;
                default:                      return WalkSpeedMultiplier;
            }
        }

        // Movement multiplier for the local player based on its CURRENT mode. Routed through
        // CurrentMode() (the _localAutoTractor LATCH) rather than the live player.State, because the
        // game flips State out of AutoTractor into Working/WorkGesture* on the frames it applies a tile.
        // Reading live State there made this return the MANUAL multiplier on work frames and the AUTO
        // multiplier on the others, oscillating the WalkingSpeed setpoint several times a second during
        // an auto session. Mirrors CurrentWorkMultiplier. Only called for the local player
        // (ApplyControllerMovementBoost guards IsRemote), so the local-player mode cache applies.
        internal static float MovementMultiplierFor(Player player)
        {
            if (!Enabled.Value || player == null) return 1.0f;
            switch (CurrentMode())
            {
                case SpeedMode.AutoTractor:   return ClampMultiplier(AutoTractorMultiplier.Value);
                case SpeedMode.ManualTractor: return ClampMultiplier(ManualTractorMultiplier.Value);
                default:                      return ClampMultiplier(WalkSpeedMultiplier.Value);
            }
        }

        // Work multiplier (plow/seed/harvest). TractorWorkSpeed/Interval only run for a tractor,
        // so the only distinction that matters is auto vs manual — taken from the latched auto flag
        // so the work-gesture frames are not misread as manual.
        internal static float CurrentWorkMultiplier()
        {
            if (!Enabled.Value) return 1.0f;
            return _localAutoTractor
                ? ClampMultiplier(AutoTractorMultiplier.Value)
                : ClampMultiplier(ManualTractorMultiplier.Value);
        }

        internal static float AutoMultiplier()
        {
            return Enabled.Value ? ClampMultiplier(AutoTractorMultiplier.Value) : 1.0f;
        }

        internal static float ManualMultiplier()
        {
            return Enabled.Value ? ClampMultiplier(ManualTractorMultiplier.Value) : 1.0f;
        }

        // Multiplier for the player's CURRENT mode (used by the leftover low-level velocity
        // patches and debug logging that have no player/work context of their own).
        internal static float CurrentMultiplier()
        {
            return Enabled.Value ? ClampMultiplier(MultiplierEntryFor(CurrentMode()).Value) : 1.0f;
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

        // Per-controller cache of the vanilla (un-boosted) WalkingSpeed and the value WE last wrote.
        // DISASM (base Player.updateCharacterControllerParameters @0x75BA70, called by the LocalPlayer
        // override @0x745A86): it rewrites WalkingSpeed (@0x30) EVERY frame for BOTH on-foot and in-vehicle,
        // selecting the constant by Player.usingVehicle (@0x108) and then the in-vehicle override scales it.
        // So in the normal case `live` is a fresh vanilla base each frame and the cache simply re-adopts it.
        // The cache exists to stay safe in the RARE frames where the field is NOT reset (the method didn't
        // run, or a future build gates the write): there we'd otherwise re-multiply our own boosted value and
        // compound (the bug a naive in-place `WalkingSpeed *= mult` is prone to). We multiply a STABLE base,
        // never the live (possibly already-boosted) field.
        private static readonly Dictionary<int, float> _baseWalkingSpeed = new Dictionary<int, float>();
        private static readonly Dictionary<int, float> _lastWrittenWalkingSpeed = new Dictionary<int, float>();

        internal static void ApplyControllerMovementBoost(Player player, string source)
        {
            if (!Enabled.Value || !EnableMovementBoost.Value) return;

            try
            {
                if (player == null || player.IsRemote) return;

                MilkCharacterController controller = player.Controller;
                if (controller == null) return;

                int id = controller.GetInstanceID();
                float live = controller.WalkingSpeed;

                // Recover a STABLE base WalkingSpeed to multiply (NOT the live, possibly-already-boosted
                // field). Normally the game rewrote WalkingSpeed this frame (see field comment), so live !=
                // our last write -> we adopt live as the fresh base. Only if live STILL equals what we wrote
                // last frame (the game did NOT reset it that frame) do we reuse the cached base, so we never
                // re-multiply an already-boosted value and compound.
                float baseSpeed;
                if (_lastWrittenWalkingSpeed.TryGetValue(id, out float lastWritten) &&
                    Math.Abs(live - lastWritten) < 0.001f &&
                    _baseWalkingSpeed.TryGetValue(id, out float cachedBase))
                {
                    baseSpeed = cachedBase;
                }
                else
                {
                    baseSpeed = live;
                    _baseWalkingSpeed[id] = baseSpeed;
                }

                // Walk / manual-tractor / auto-tractor each get their own multiplier.
                float multiplier = MovementMultiplierFor(player);
                if (multiplier <= 1.0f)
                {
                    // Not boosting this frame: ensure no stale boosted value is left in the field, and drop
                    // our marker so next frame re-reads the live value as the base.
                    if (Math.Abs(live - baseSpeed) > 0.001f) controller.WalkingSpeed = baseSpeed;
                    _lastWrittenWalkingSpeed.Remove(id);
                    return;
                }

                float after = baseSpeed * multiplier;

                // The character controller hard-caps EFFECTIVE velocity at the game's MaxAbsolutePlayerSpeed.
                // Setting WalkingSpeed far above the cap makes the controller stutter/stall (manual x10 ->
                // WalkingSpeed 55 -> velocity bounced 0..7.5). So clamp the setpoint to the LIVE cap: vanilla
                // 7.7 in anti-cheat mode, or the RVA-raised MaxMovementSpeedCap when solo (so walk/manual can
                // actually exceed 7.7 now that ApplyMovementSpeedCapPatch lifted the game's limit to match).
                float moveCap = RespectAntiCheatCap.Value
                    ? MovementSpeed_AntiCheatMax
                    : Math.Max(MovementSpeed_AntiCheatMax, MaxMovementSpeedCap.Value);
                if (after > moveCap)
                    after = moveCap;

                controller.WalkingSpeed = after;
                _lastWrittenWalkingSpeed[id] = after;

                if (DebugLog.Value)
                    Log.LogInfo($"[move] {source} ({CurrentMode()}): base {baseSpeed:F2} x{multiplier} -> {after:F2}");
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

                float multiplier = ManualMultiplier();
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

                float multiplier = AutoMultiplier();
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

            float multiplier = AutoMultiplier();
            if (multiplier <= 1.0f) return;

            try
            {
                NumericMember speedMember = _autoTractorSpeedMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeed");
                NumericMember speedLerpMember = _autoTractorSpeedLerpMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeedLerp");
                if (!speedMember.Resolved || !speedLerpMember.Resolved)
                {
                    WarnAutoMovementFieldsOnce("auto speed fields not found");
                    return;
                }

                if (!RespectAntiCheatCap.Value && player.limitTractorSpeed)
                    player.limitTractorSpeed = false;

                float speed = speedMember.GetFloat(player);
                float speedLerp = speedLerpMember.GetFloat(player);
                int playerId = player.GetInstanceID();

                if (LastAdjustedAutoSpeeds.TryGetValue(playerId, out AutoSpeedSnapshot previous) &&
                    Approximately(speed, previous.Speed) &&
                    Approximately(speedLerp, previous.SpeedLerp))
                    return;

                float boostedSpeed = BoostAutoSpeedValue(speed, multiplier);
                float boostedSpeedLerp = BoostAutoSpeedLerpValue(speedLerp, multiplier, boostedSpeed);

                speedMember.SetFloat(player, boostedSpeed);
                speedLerpMember.SetFloat(player, boostedSpeedLerp);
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
                NumericMember speedMember = _autoTractorSpeedMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeed");
                NumericMember speedLerpMember = _autoTractorSpeedLerpMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeedLerp");
                float speed = !speedMember.Resolved
                    ? 0f
                    : speedMember.GetFloat(player);
                float speedLerp = !speedLerpMember.Resolved
                    ? 0f
                    : speedLerpMember.GetFloat(player);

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

                Vector3 currentVelocity = controller.CurrentVelocity;
                Vector3 walkVelocity = controller.WalkVelocity;
                float currentHorizontal = new Vector2(currentVelocity.x, currentVelocity.z).magnitude;
                float walkHorizontal = new Vector2(walkVelocity.x, walkVelocity.z).magnitude;

                _lastManualDiagnosticsLog = Time.realtimeSinceStartup;
                Log.LogInfo($"[manual-diag] walking={controller.WalkingSpeed:F2}, " +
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

            float multiplier = AutoMultiplier();
            if (multiplier <= 1.0f) return;

            try
            {
                NumericMember startTimeMember = _autoTractorStartTimeMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorStartTime");
                if (!startTimeMember.Resolved)
                {
                    WarnAutoTractorStartTimeOnce("field not found");
                    return;
                }

                double currentStart = startTimeMember.GetDouble(player);
                int playerId = player.GetInstanceID();
                if (LastAdjustedAutoStarts.TryGetValue(playerId, out double previousAdjusted) &&
                    Math.Abs(currentStart - previousAdjusted) < 0.0001)
                    return;

                double savedWait = AutoTractorMinimumStopTime - (AutoTractorMinimumStopTime / multiplier);
                double adjustedStart = currentStart - savedWait;
                startTimeMember.SetDouble(player, adjustedStart);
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

        internal sealed class NumericMember
        {
            private readonly PropertyInfo? _prop;
            private readonly FieldInfo? _field;

            private NumericMember(PropertyInfo? prop, FieldInfo? field)
            {
                _prop = prop;
                _field = field;
            }

            internal bool Resolved => _prop != null || _field != null;
            internal string Kind => _prop != null ? "property" : (_field != null ? "field" : "none");

            internal static NumericMember Resolve(Type type, string name)
            {
                PropertyInfo? prop = AccessTools.Property(type, name);
                if (prop != null && prop.CanRead && prop.CanWrite)
                    return new NumericMember(prop, null);

                FieldInfo? field = AccessTools.Field(type, name);
                return new NumericMember(null, field);
            }

            internal float GetFloat(object instance)
            {
                object? value = GetValue(instance);
                return value == null ? 0f : Convert.ToSingle(value);
            }

            internal void SetFloat(object instance, float value)
            {
                SetValue(instance, value);
            }

            internal double GetDouble(object instance)
            {
                object? value = GetValue(instance);
                return value == null ? 0d : Convert.ToDouble(value);
            }

            internal void SetDouble(object instance, double value)
            {
                SetValue(instance, value);
            }

            private object? GetValue(object instance)
            {
                return _prop != null ? _prop.GetValue(instance) : _field?.GetValue(instance);
            }

            private void SetValue(object instance, object value)
            {
                if (_prop != null) _prop.SetValue(instance, value);
                else _field?.SetValue(instance, value);
            }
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
        // Set once if IMGUI throws (e.g. "Method unstripping failed" after a game update) so we stop
        // re-throwing every frame the popup is visible. Mirrors AutoSellMod's OnGUI fail-safe.
        private static bool _guiUnsupported;

        private void Update()
        {
            if (Input.GetKeyDown(Plugin.ToggleKey.Value))
            {
                bool now = !Plugin.Enabled.Value;
                Plugin.Enabled.Value = now;
                Plugin.ApplyWorkThrottleBypass();   // keep throttle state in sync with on/off
                Popup(now
                    ? $"Speed Boost: ON  (walk x{Plugin.WalkSpeedMultiplier.Value}, manual x{Plugin.ManualTractorMultiplier.Value}, auto x{Plugin.AutoTractorMultiplier.Value})"
                    : "Speed Boost: OFF");
            }
            if (Input.GetKeyDown(Plugin.SpeedUpKey.Value))   AdjustMultiplier(+Plugin.MultiplierStep.Value);
            if (Input.GetKeyDown(Plugin.SpeedDownKey.Value)) AdjustMultiplier(-Plugin.MultiplierStep.Value);
        }

        // Adjusts the multiplier for whatever mode you're currently in (walk / manual tractor / auto tractor).
        private void AdjustMultiplier(float delta)
        {
            Plugin.SpeedMode mode = Plugin.CurrentMode();
            ConfigEntry<float> entry = Plugin.MultiplierEntryFor(mode);
            float v = Plugin.ClampMultiplier(entry.Value + delta);
            entry.Value = v;

            string modeLabel = mode == Plugin.SpeedMode.AutoTractor   ? "Auto Tractor"
                             : mode == Plugin.SpeedMode.ManualTractor ? "Manual Tractor"
                             :                                          "Walk";
            string note = !Plugin.Enabled.Value ? "  (boost OFF — press " + Plugin.ToggleKey.Value + ")"
                        : Plugin.RespectAntiCheatCap.Value ? "  (cap on — set RespectAntiCheatCap=false to exceed)"
                        : "";
            Popup($"{modeLabel} Speed: x{v}{note}");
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
            if (_guiUnsupported) return;
            try
            {
                var style = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold };
                style.normal.textColor = Color.black;
                GUI.Label(new Rect(22, 22, 760, 40), _popupText, style);
                style.normal.textColor = Color.white;
                GUI.Label(new Rect(20, 20, 760, 40), _popupText, style);
            }
            catch (System.Exception e)
            {
                // IMGUI not unstrippable on this build — disable the popup for the session instead of
                // throwing every frame. Hotkeys still work. Set ShowTogglePopup=false to silence for good.
                _guiUnsupported = true;
                Plugin.Log.LogWarning($"[qol] Toggle popup disabled this session: IMGUI unavailable " +
                                      $"({e.GetType().Name}: {e.Message}).");
            }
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
            float m = Plugin.CurrentWorkMultiplier();   // auto vs manual, picked from the cached state
            if (Plugin.Enabled.Value)
            {
                __result *= m;
                if (Plugin.RespectAntiCheatCap.Value && __result > Plugin.TractorWorkSpeed_Max)
                    __result = Plugin.TractorWorkSpeed_Max;
            }
            _calls++;
            if (Plugin.DebugLog.Value && Time.realtimeSinceStartup - _lastLog > 1f)
            {
                _lastLog = Time.realtimeSinceStartup;
                Plugin.Log.LogInfo($"[dbg] TractorWorkSpeed #{_calls} en={Plugin.Enabled.Value} " +
                                   $"x{m} ({Plugin.CurrentMode()}) {before:F3} -> {__result:F3}");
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
            float m = Plugin.CurrentWorkMultiplier();   // auto vs manual, picked from the cached state
            if (Plugin.Enabled.Value)
            {
                if (m > 0f) __result /= m;
                if (Plugin.RespectAntiCheatCap.Value && __result < Plugin.TractorWorkInterval_MinLimit)
                    __result = Plugin.TractorWorkInterval_MinLimit;
            }
            _calls++;
            if (Plugin.DebugLog.Value && Time.realtimeSinceStartup - _lastLog > 1f)
            {
                _lastLog = Time.realtimeSinceStartup;
                Plugin.Log.LogInfo($"[dbg] TractorWorkInterval #{_calls} en={Plugin.Enabled.Value} " +
                                   $"x{m} ({Plugin.CurrentMode()}) {before:F3} -> {__result:F3}");
            }
        }
    }

    internal static class WorkThrottle_Patch
    {
        static float _lastLog = -999f;

        internal static void Postfix(ref bool __result)
        {
            bool before = __result;
            // DISASM-VERIFIED (0x74CDE0 + caller PerformWork 0x751CFF): CheckWorkThrottle TRUE = "do the work
            // / not throttled", FALSE = "throttled, skip". To BYPASS the self-throttle we must force TRUE.
            // (The previous `__result = false` was inverted — it forced the THROTTLED value; it was masked
            // because the static SkipWorkThrottle flag already makes vanilla return true and suppresses the
            // throttle so this postfix rarely fires, but the direction was wrong and is now corrected.)
            if (Plugin.Enabled.Value && Plugin.BypassWorkThrottle.Value && !Plugin.RespectAntiCheatCap.Value)
                __result = true;

            if (Plugin.DebugLog.Value && !before && __result && Time.realtimeSinceStartup - _lastLog > 1f)
            {
                _lastLog = Time.realtimeSinceStartup;
                Plugin.Log.LogInfo("[throttle] CheckWorkThrottle forced do-work (bypass).");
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

    // Always-on: caches the local player's current state (walk / manual tractor / auto tractor)
    // so the static TractorWorkSpeed/Interval patches and the hotkeys know which multiplier to use.
    internal static class LocalPlayerStateCache_Patch
    {
        internal static void Postfix(LocalPlayer __instance)
        {
            Plugin.CacheLocalPlayerState(__instance);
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
                                   $"x{Plugin.CurrentMultiplier()} horizSpeed {before:F2} -> {after:F2}");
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
                                   $"x{Plugin.CurrentMultiplier()} horizSpeed {before:F2} -> {after:F2}");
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
