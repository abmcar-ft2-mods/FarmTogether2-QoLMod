using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;            // IL2CPP flavor: provides BasePlugin (NOT BaseUnityPlugin)
using HarmonyLib;                      // HarmonyX (HarmonyLib), transitive via the BepInEx NuGet package
using Il2CppInterop.Runtime.Attributes;
using Logic;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using UnityEngine;                     // Input / KeyCode / OnGUI / Time — from BepInEx/interop

// FarmTogether2.QoLMod — Tractor Speed mod
// ------------------------------------------------------------------
// Patches two static methods on GameGlobals.Game (verified from dump/dump.cs):
//   public static float TractorWorkSpeed(FarmFeatureLevel tractorLevel)              (higher = faster)
//   public static float TractorWorkInterval(FarmFeatureLevel tractorLevel, bool useLegacy, bool isMoving)  (lower = faster)
//
// Implementation notes:
//   * Three independent multipliers — WalkSpeedMultiplier / ManualTractorMultiplier /
//     AutoTractorMultiplier — each clamped to 1..10. Manual & auto scale movement AND work
//     rate; walk scales on-foot movement. Hotkeys adjust the one for your current mode.
//   * RespectAntiCheatCap defaults FALSE (solo) so the multiplier truly applies.
//   * Every required target and callback is resolved before one Harmony transaction;
//     failure removes and verifies all callbacks owned by this plugin GUID.
//   * BypassWorkThrottle uses shared ownership around the process-global
//     Player.SkipWorkThrottle flag instead of overwriting another plugin's request.
//
// Harmony callbacks and several game fields/statics are process-global. Instance-level
// movement helpers skip remote LocalPlayer objects where the game exposes that distinction.
// Multiplayer policy and server-side behavior are outside this plugin's guarantees.
// Hotkeys (rebindable in cfg): F8 toggle, '='/'+' faster, '-' slower.

namespace FarmTogether2.QoLMod
{
    [BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
    public class Plugin : BasePlugin
    {
        internal static new ManualLogSource Log = null!;

        internal static ConfigEntry<bool> Enabled = null!;
        internal static ConfigEntry<float> WalkSpeedMultiplier = null!;
        internal static ConfigEntry<float> ManualTractorMultiplier = null!;
        internal static ConfigEntry<float> AutoTractorMultiplier = null!;
        internal static ConfigEntry<float> MaxMovementSpeedCap = null!;
        internal static ConfigEntry<bool> RespectAntiCheatCap = null!;
        internal static ConfigEntry<bool> BypassWorkThrottle = null!;
        internal static ConfigEntry<bool> EnableMovementBoost = null!;
        internal static ConfigEntry<bool> EnableManualPhysicalMovementBoost = null!;
        internal static ConfigEntry<float> ManualPhysicalSpeedCap = null!;
        internal static ConfigEntry<bool> EnableAutoMovementBoost = null!;
        internal static ConfigEntry<bool> EnableAutoPhysicalMovementBoost = null!;
        internal static ConfigEntry<float> AutoPhysicalSpeedCap = null!;
        internal static ConfigEntry<bool> EnableAutoInternalClampPatch = null!;
        internal static ConfigEntry<float> AutoInternalSpeedCap = null!;
        internal static ConfigEntry<float> AutoInternalWorkIntervalFloor = null!;
        internal static ConfigEntry<bool> EnableAutoStopBoost = null!;
        internal static ConfigEntry<KeyCode> ToggleKey = null!;
        internal static ConfigEntry<KeyCode> SpeedUpKey = null!;
        internal static ConfigEntry<KeyCode> SpeedDownKey = null!;
        internal static ConfigEntry<float> MultiplierStep = null!;
        internal static ConfigEntry<bool> ShowTogglePopup = null!;
        internal static ConfigEntry<bool> DebugLog = null!;

        // Anti-cheat limits from GameGlobals.Game (dump.cs ~3399-3405) — used only when
        // RespectAntiCheatCap is true.
        internal const float TractorWorkSpeed_Max = 3.125f;
        internal const float TractorWorkInterval_MinLimit = 0.176f;
        internal const float MovementSpeed_AntiCheatMax = 7.7f;   // vanilla MaxAbsolutePlayerSpeed
        internal const float MaxMovementSpeedCap_Max = 20.0f;  // high values can still make the KCC jitter
        internal const float AutoInternalSpeedCap_Max = 16.0f;
        internal const float AutoTractorMinimumStopTime = 0.5f;
        internal const float AutoTractorLerpTargetRatio = 3.0f;
        internal const float AutoInternalSpeedCap_Default = 3.75f;
        internal const float AutoInternalWorkIntervalFloor_Default = 0.176f;

        // RVAs of two inlined float constants in LocalPlayer.Update's auto-tractor clamp,
        // living in GameAssembly.dll's .rdata (floor at the lower addr, cap at +4). They SHIFT on
        // every game update. For Steam build 26706497, 0.176f is unique in the image and the
        // next four bytes are 3.75f. 3.75f also occurs elsewhere, so the cap address is the
        // unique adjacent pair, not a search for 3.75f alone. The native patch manager
        // skips stale addresses after checking the exact file hashes, module bounds and values.
        private const int GameAssembly_AutoWorkIntervalFloor_Rva = 0x1B3D694;
        private const int GameAssembly_AutoSpeedCap_Rva = 0x1B3D698;
        // MaxAbsolutePlayerSpeed=7.7 in .rdata, globally unique.
        private const int GameAssembly_MaxAbsoluteSpeed_Rva = 0x1B3CDBC;
        private const uint PageExecuteReadWrite = 0x40;
        private const string ExpectedGameAssemblySha256 = "59e12cfc960591d0636584f77d2d3befa14f26a394628a16f8b117f186fa2df5";
        private const string ExpectedGlobalMetadataSha256 = "74c9138f2a21928f0ebb20eb61fc3ea9bb7b7e5a70867af0e58cbd970294788c";

        // Hotkey adjust range. Upper bound is generous now that the cap is opt-in.
        internal const float MinMultiplier = 1.0f;
        internal const float MaxMultiplier = 20.0f;

        private readonly Harmony _harmony = new Harmony(MyPluginInfo.PLUGIN_GUID);
        private HotkeyBehaviour? _hotkeyBehaviour;
        private bool _ownsRuntimeLease;
        private static readonly StableFloatPairTracker<int> AutoSpeedPairs = new StableFloatPairTracker<int>();
        private static readonly Dictionary<int, LocalPlayer> AutoSpeedPlayers = new Dictionary<int, LocalPlayer>();
        private static readonly Dictionary<int, OwnedAutoStopState> OwnedAutoStops = new Dictionary<int, OwnedAutoStopState>();
        private static readonly Dictionary<int, OwnedLimitTractorSpeedState> OwnedLimitTractorSpeed = new Dictionary<int, OwnedLimitTractorSpeedState>();
        private static readonly TractorModeLatch LocalModeLatch = new TractorModeLatch();
        private static readonly RuntimeLifecycleState RuntimeLifecycle = new RuntimeLifecycleState();
        private static readonly RuntimeOwnerLease<Plugin, HotkeyBehaviour> RuntimeLease =
            new RuntimeOwnerLease<Plugin, HotkeyBehaviour>();
        private static readonly PerSourceLogThrottle MovementDebugLogThrottle = new PerSourceLogThrottle();
        private static readonly object CallbackFailureLogLock = new object();
        private static readonly HashSet<string> LoggedCallbackFailures = new HashSet<string>(StringComparer.Ordinal);
        private static readonly object RuntimeStateLock = new object();
        private static NumericMember? _autoTractorStartTimeMember;
        private static NumericMember? _autoTractorSpeedMember;
        private static NumericMember? _autoTractorSpeedLerpMember;
        private static MethodInfo? _overrideVelocitySetter;
        private static ProcessNativeFloatMemory? _nativeFloatMemory;
        private static NativeFloatPatchSet? _autoInternalClampPatches;
        private static NativeFloatPatchSet? _movementSpeedCapPatch;
        private static volatile bool _autoInternalClampPatchActive;
        private static volatile bool _movementSpeedCapPatchActive;
        private static volatile bool _movementSpeedCapPatchUncertain;
        private static volatile bool _movementSpeedCapVerifiedActive;
        private static bool _runtimeSettingsSubscribed;
        private static VerifiedNativeModule? _verifiedNativeModule;
        private static bool _warnedAutoTractorStartTime;
        private static bool _warnedAutoMovementFields;
        private static bool _warnedAutoOverrideVelocitySetter;
        private static float _lastAutoMovementDebugLog = -999f;
        private static float _lastAutoVelocityDebugLog = -999f;
        private static float _lastAutoDiagnosticsLog = -999f;
        private static float _lastManualDiagnosticsLog = -999f;

        public override void Load()
        {
            if (!RuntimeLease.TryAcquire(this))
            {
                throw new InvalidOperationException(
                    "FarmTogether2.QoLMod already owns the process-wide runtime lease.");
            }

            _ownsRuntimeLease = true;
            Log = base.Log;
            RuntimeLifecycle.BeginLoad();

            try
            {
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
                    "Experimental: boost manual tractor's actual movement velocity. The low-level hook is only " +
                    "registered at startup, so changing this setting requires a game restart. Leave false if movement gets stuck.");
                ManualPhysicalSpeedCap = Config.Bind("Tractor", "ManualPhysicalSpeedCap", 10.0f,
                    "Maximum actual horizontal speed for manually driven tractor. Values above 0 apply a cap; " +
                    "set 0 for no additional physical speed cap. Disable EnableManualPhysicalMovementBoost to use only WalkingSpeed scaling.");
                EnableAutoMovementBoost = Config.Bind("Tractor", "EnableAutoMovementBoost", true,
                    "Boost auto-tractor movement by scaling LocalPlayer autoTractorSpeed properties. " +
                    "This is separate because auto mode does not use normal tractor WalkingSpeed.");
                EnableAutoPhysicalMovementBoost = Config.Bind("Tractor", "EnableAutoPhysicalMovementBoost", false,
                    "After LocalPlayer.Update, actively scale the auto tractor's actual OverrideVelocity with an optional cap. " +
                    "This uses the existing LocalPlayer callback and does not patch ref-vector or global KCC callbacks.");
                AutoPhysicalSpeedCap = Config.Bind("Tractor", "AutoPhysicalSpeedCap", 5.5f,
                    "Maximum horizontal physics speed for auto tractor. Higher is faster but can overshoot targets and get stuck.");
                EnableAutoInternalClampPatch = Config.Bind("Tractor", "EnableAutoInternalClampPatch", true,
                    "Patch LocalPlayer.Update's hardcoded auto-tractor speed/interval clamps. " +
                    "This is the preferred auto-mode speed path; it does not touch the physics controller.");
                AutoInternalSpeedCap = Config.Bind("Tractor", "AutoInternalSpeedCap", MovementSpeed_AntiCheatMax,
                    "Replacement for LocalPlayer.Update's hardcoded auto-tractor speed cap (vanilla 3.125). " +
                    $"7.7 is the conservative movement limit; values up to {AutoInternalSpeedCap_Max} are accepted, " +
                    "but higher values can overshoot turns/tiles.");
                AutoInternalWorkIntervalFloor = Config.Bind("Tractor", "AutoInternalWorkIntervalFloor", 0.02f,
                    "Replacement for LocalPlayer.Update's hardcoded auto-tractor work interval floor (vanilla 0.176).");
                EnableAutoStopBoost = Config.Bind("Experimental", "EnableAutoStopBoost", false,
                    "Experimental auto-tractor stop-time boost. Leave FALSE if auto tractor gets stuck.");

                WalkSpeedMultiplier.Value = ClampMultiplier(WalkSpeedMultiplier.Value);
                ManualTractorMultiplier.Value = ClampMultiplier(ManualTractorMultiplier.Value);
                AutoTractorMultiplier.Value = ClampMultiplier(AutoTractorMultiplier.Value);
                MaxMovementSpeedCap.Value = Clamp(MaxMovementSpeedCap.Value, MovementSpeed_AntiCheatMax, MaxMovementSpeedCap_Max);

                PrepareRuntimeCapabilities();

                if (!InstallHarmonyPatchesTransactional())
                {
                    Log.LogError($"Plugin {MyPluginInfo.PLUGIN_NAME} remains inactive because required Harmony patches were not installed atomically.");
                    if (!TryDeactivateAndCleanup("Harmony installation rollback"))
                        Log.LogError("Harmony installation rollback was incomplete; the runtime lease remains held.");
                    return;
                }

                SubscribeRuntimeSettingChanges();
                RuntimeLifecycle.MarkStateReady();
                if (!ReconcileRuntimeState("initial load"))
                {
                    throw new InvalidOperationException(
                        "Initial runtime reconciliation failed; callbacks remain inactive.");
                }
                if (!RuntimeLease.TryBeginComponentCreation(this))
                    throw new InvalidOperationException("Could not begin hotkey component creation.");

                HotkeyBehaviour returnedBehaviour;
                try
                {
                    returnedBehaviour = AddComponent<HotkeyBehaviour>();
                }
                finally
                {
                    RuntimeLease.EndComponentCreation(this);
                }

                if (returnedBehaviour == null ||
                    !RuntimeLease.TryConfirmComponent(
                        this,
                        returnedBehaviour,
                        out HotkeyBehaviour ownedBehaviour,
                        static (registered, returned) =>
                            registered.Pointer != IntPtr.Zero &&
                            registered.Pointer == returned.Pointer))
                {
                    throw new InvalidOperationException("Hotkey component ownership could not be confirmed.");
                }

                _hotkeyBehaviour = ownedBehaviour;
                _hotkeyBehaviour.Activate();
                RuntimeLifecycle.Activate();

                Log.LogInfo($"Plugin {MyPluginInfo.PLUGIN_NAME} v{MyPluginInfo.PLUGIN_VERSION} is active. " +
                            $"walk x{WalkSpeedMultiplier.Value}, manual x{ManualTractorMultiplier.Value}, auto x{AutoTractorMultiplier.Value}, " +
                            $"clamp={(RespectAntiCheatCap.Value ? "ON" : "OFF")}, " +
                            $"throttleBypass={BypassWorkThrottle.Value}, " +
                            $"autoPhysics={(EnableAutoPhysicalMovementBoost.Value ? AutoPhysicalSpeedCap.Value.ToString("F1") : "OFF")}, " +
                            $"autoInternal={(EnableAutoInternalClampPatch.Value && !RespectAntiCheatCap.Value ? $"{AutoInternalSpeedCap.Value:F2}/{AutoInternalWorkIntervalFloor.Value:F3}" : "OFF")}, " +
                            $"moveCap={(RespectAntiCheatCap.Value ? MovementSpeed_AntiCheatMax.ToString("F1") : MaxMovementSpeedCap.Value.ToString("F1"))}. " +
                            $"Keys: Toggle={ToggleKey.Value}, Up={SpeedUpKey.Value}, Down={SpeedDownKey.Value}. " +
                            $"Currently {(Enabled.Value ? "ON" : "OFF")}.");
            }
            catch (Exception error)
            {
                Log.LogError($"Could not complete runtime activation: {error}");
                if (_ownsRuntimeLease && !TryDeactivateAndCleanup("activation rollback"))
                    Log.LogError("Activation rollback was incomplete; runtime callbacks remain fail-closed and the runtime lease remains held.");
            }
        }

        public override bool Unload()
        {
            if (!_ownsRuntimeLease)
                return true;

            bool released = TryDeactivateAndCleanup("unload");
            if (!released)
            {
                base.Log.LogError(
                    "[unload] Cleanup is incomplete; the process-wide runtime lease remains held.");
            }

            return released;
        }

        internal static bool RuntimeActive => RuntimeLifecycle.RuntimeActive;

        internal static bool TryRegisterCreatingHotkeyBehaviour(HotkeyBehaviour behaviour)
        {
            return RuntimeLease.TryRegisterCreatingComponent(behaviour);
        }

        internal static void SafeLogCallbackFailure(string source, Exception error)
        {
            try
            {
                lock (CallbackFailureLogLock)
                {
                    if (!LoggedCallbackFailures.Add(source))
                        return;
                }

                Log.LogWarning($"[{source}] Callback failure was contained: " +
                               $"{error.GetType().Name}: {error.Message}");
            }
            catch
            {
                // Exceptions must never cross a Unity or Harmony callback boundary through logging.
            }
        }

        private static void SafeLogWarning(string message)
        {
            try
            {
                Log.LogWarning(message);
            }
            catch
            {
                // Runtime failure reporting must not create a second callback failure.
            }
        }

        private static void SafeLogError(string message)
        {
            try
            {
                Log.LogError(message);
            }
            catch
            {
                // Runtime failure reporting must not create a second callback failure.
            }
        }

        private bool TryDeactivateAndCleanup(string reason)
        {
            if (!_ownsRuntimeLease)
                return true;

            bool released = RuntimeLease.TryCleanupAndRelease(
                this,
                behaviour => TryDeactivateAndCleanupOwnedState(reason, behaviour));
            if (released)
            {
                _hotkeyBehaviour = null;
                _ownsRuntimeLease = false;
            }

            return released;
        }

        private bool TryDeactivateAndCleanupOwnedState(
            string reason,
            HotkeyBehaviour? ownedBehaviour)
        {
            RuntimeLifecycle.BeginCleanup();
            bool success = true;

            if (ownedBehaviour != null)
            {
                try
                {
                    ownedBehaviour.Deactivate();
                }
                catch (Exception error)
                {
                    success = false;
                    Log.LogError($"[{reason}] Could not deactivate the hotkey component: {error}");
                }
            }

            try
            {
                UnsubscribeRuntimeSettingChanges();
            }
            catch (Exception error)
            {
                success = false;
                Log.LogError($"[{reason}] Could not unsubscribe runtime settings: {error}");
            }

            lock (RuntimeStateLock)
            {
                if (_autoInternalClampPatches != null)
                {
                    NativeFloatPatchSetResult result = _autoInternalClampPatches.Reconcile(false);
                    _autoInternalClampPatchActive = result.Active;
                    LogNativePatchResult("auto-internal", reason, result);
                    if (_autoInternalClampPatches.HasCleanupObligation)
                        success = false;
                }

                if (_movementSpeedCapPatch != null)
                {
                    NativeFloatPatchSetResult result = _movementSpeedCapPatch.Reconcile(false);
                    _movementSpeedCapPatchActive = result.Active;
                    _movementSpeedCapPatchUncertain = result.Uncertain;
                    _movementSpeedCapVerifiedActive = false;
                    LogNativePatchResult("move-cap", reason, result);
                    if (_movementSpeedCapPatch.HasCleanupObligation)
                        success = false;
                }

                if (!SharedWorkThrottleBypass.SetOwner(MyPluginInfo.PLUGIN_GUID, false, Log) ||
                    SharedWorkThrottleBypass.HasOwner(MyPluginInfo.PLUGIN_GUID))
                {
                    success = false;
                    Log.LogError($"[{reason}] Shared work-throttle owner cleanup failed.");
                }

                if (!RestoreOwnedWalkingSpeeds()) success = false;
                if (!RestoreOwnedAutoSpeedPairs()) success = false;
                if (!RestoreOwnedLimitTractorSpeedValues()) success = false;
                if (!RestoreOwnedAutoStopValues()) success = false;
            }

            if (!RemoveOwnedHarmonyPatchesAndVerify(reason))
                success = false;

            if (success)
            {
                try
                {
                    _nativeFloatMemory = null;
                    _autoInternalClampPatches = null;
                    _movementSpeedCapPatch = null;
                    _verifiedNativeModule = null;
                    _autoInternalClampPatchActive = false;
                    _movementSpeedCapPatchActive = false;
                    _movementSpeedCapPatchUncertain = false;
                    _movementSpeedCapVerifiedActive = false;
                    MovementDebugLogThrottle.Reset();
                    lock (CallbackFailureLogLock)
                        LoggedCallbackFailures.Clear();
                    RuntimeLifecycle.CompleteCleanup(LocalModeLatch);
                }
                catch (Exception error)
                {
                    success = false;
                    Log.LogError($"[{reason}] Could not finalize cleared runtime state: {error}");
                }
            }

            if (success && ownedBehaviour != null)
            {
                try
                {
                    UnityEngine.Object.Destroy(ownedBehaviour);
                }
                catch (Exception error)
                {
                    success = false;
                    Log.LogError($"[{reason}] Could not destroy the hotkey component: {error}");
                }
            }

            if (success)
            {
                try
                {
                    Log.LogInfo($"[{reason}] Plugin state was fully restored, the exact hotkey component was destroyed, and Harmony owner residue is zero.");
                }
                catch
                {
                    // Cleanup success must not depend on diagnostic logging.
                }
            }
            else
            {
                Log.LogError($"[{reason}] Cleanup is incomplete; runtime callbacks remain disabled and cleanup can be retried.");
            }

            return success;
        }

        // Player.SkipWorkThrottle is a public static bool (global namespace, dump.cs ~22503).
        // Shared with FarmhandSpeedMod through AppDomain data so one mod cannot lower the
        // global flag while another enabled mod still needs the bypass.
        internal static bool ApplyWorkThrottleBypass()
        {
            // SkipWorkThrottle is the GAME's real bypass lever (disasm 0x74CDE0:
            // SkipWorkThrottle!=0 => CheckWorkThrottle returns TRUE = do-work). It must still
            // be lowerable when every owner turns off, hence the shared owner map instead of
            // per-mod blind writes.
            bool want = RuntimeFeaturePolicy.ShouldOwnWorkThrottle(
                Enabled.Value,
                BypassWorkThrottle.Value,
                RespectAntiCheatCap.Value);
            bool synchronized = SharedWorkThrottleBypass.SetOwner(MyPluginInfo.PLUGIN_GUID, want, Log);
            if (!synchronized)
                SafeLogWarning("[throttle] Failed to reconcile shared ownership; runtime callbacks remain inactive.");
            return synchronized;
        }

        private static void SubscribeRuntimeSettingChanges()
        {
            if (_runtimeSettingsSubscribed) return;
            _runtimeSettingsSubscribed = true;
            try
            {
                Enabled.SettingChanged += OnRuntimeSettingChanged;
                RespectAntiCheatCap.SettingChanged += OnRuntimeSettingChanged;
                BypassWorkThrottle.SettingChanged += OnRuntimeSettingChanged;
                EnableMovementBoost.SettingChanged += OnRuntimeSettingChanged;
                EnableManualPhysicalMovementBoost.SettingChanged += OnRuntimeSettingChanged;
                ManualPhysicalSpeedCap.SettingChanged += OnRuntimeSettingChanged;
                EnableAutoMovementBoost.SettingChanged += OnRuntimeSettingChanged;
                EnableAutoPhysicalMovementBoost.SettingChanged += OnRuntimeSettingChanged;
                AutoPhysicalSpeedCap.SettingChanged += OnRuntimeSettingChanged;
                EnableAutoInternalClampPatch.SettingChanged += OnRuntimeSettingChanged;
                AutoInternalSpeedCap.SettingChanged += OnRuntimeSettingChanged;
                AutoInternalWorkIntervalFloor.SettingChanged += OnRuntimeSettingChanged;
                EnableAutoStopBoost.SettingChanged += OnRuntimeSettingChanged;
                MaxMovementSpeedCap.SettingChanged += OnRuntimeSettingChanged;
            }
            catch
            {
                UnsubscribeRuntimeSettingChanges();
                throw;
            }
        }

        private static void UnsubscribeRuntimeSettingChanges()
        {
            if (!_runtimeSettingsSubscribed) return;
            Enabled.SettingChanged -= OnRuntimeSettingChanged;
            RespectAntiCheatCap.SettingChanged -= OnRuntimeSettingChanged;
            BypassWorkThrottle.SettingChanged -= OnRuntimeSettingChanged;
            EnableMovementBoost.SettingChanged -= OnRuntimeSettingChanged;
            EnableManualPhysicalMovementBoost.SettingChanged -= OnRuntimeSettingChanged;
            ManualPhysicalSpeedCap.SettingChanged -= OnRuntimeSettingChanged;
            EnableAutoMovementBoost.SettingChanged -= OnRuntimeSettingChanged;
            EnableAutoPhysicalMovementBoost.SettingChanged -= OnRuntimeSettingChanged;
            AutoPhysicalSpeedCap.SettingChanged -= OnRuntimeSettingChanged;
            EnableAutoInternalClampPatch.SettingChanged -= OnRuntimeSettingChanged;
            AutoInternalSpeedCap.SettingChanged -= OnRuntimeSettingChanged;
            AutoInternalWorkIntervalFloor.SettingChanged -= OnRuntimeSettingChanged;
            EnableAutoStopBoost.SettingChanged -= OnRuntimeSettingChanged;
            MaxMovementSpeedCap.SettingChanged -= OnRuntimeSettingChanged;
            _runtimeSettingsSubscribed = false;
        }

        private static void OnRuntimeSettingChanged(object? sender, EventArgs args)
        {
            if (!RuntimeLifecycle.RuntimeStateReady)
                return;

            try
            {
                if (!ReconcileRuntimeState("configuration changed"))
                {
                    SafeLogError(
                        "[configuration changed] Runtime reconciliation failed; callbacks remain inactive until a later reconciliation succeeds.");
                    return;
                }

                RuntimeLifecycle.Activate();
            }
            catch (Exception error)
            {
                try
                {
                    RuntimeLifecycle.RecordReconcileResult(false);
                }
                catch
                {
                    // A concurrent cleanup may already have closed the lifecycle state.
                }
                SafeLogCallbackFailure(nameof(OnRuntimeSettingChanged), error);
            }
        }

        private static bool ReconcileRuntimeState(string reason)
        {
            lock (RuntimeStateLock)
            {
                if (!RuntimeLifecycle.RuntimeStateReady)
                    return false;

                try
                {
                    bool sharedThrottleSynchronized = ApplyWorkThrottleBypass();
                    if (!sharedThrottleSynchronized)
                    {
                        RuntimeLifecycle.RecordReconcileResult(false);
                        return false;
                    }

                    ReconcileAutoInternalClampPatch(reason);
                    ReconcileMovementSpeedCapPatch(reason);
                    bool managedOwnershipSynchronized = ReconcileManagedOwnership();
                    if (!managedOwnershipSynchronized)
                    {
                        RuntimeLifecycle.RecordReconcileResult(false);
                        return false;
                    }

                    RuntimeLifecycle.RecordReconcileResult(true);
                    return true;
                }
                catch (Exception error)
                {
                    try
                    {
                        RuntimeLifecycle.RecordReconcileResult(false);
                    }
                    catch
                    {
                        // A concurrent cleanup may already have closed the lifecycle state.
                    }
                    SafeLogCallbackFailure(nameof(ReconcileRuntimeState), error);
                    return false;
                }
            }
        }

        private static class SharedWorkThrottleBypass
        {
            private const string OwnersKey = "FarmTogether2.Mods.SkipWorkThrottleOwners";
            private static readonly SharedOwnerCoordinator Coordinator = new SharedOwnerCoordinator();

            internal static bool SetOwner(string owner, bool want, ManualLogSource log)
            {
                try
                {
                    Dictionary<string, bool> owners = GetOwners();
                    lock (owners)
                    {
                        bool synchronized = Coordinator.TrySetOwner(
                            owners,
                            owner,
                            want,
                            value => Player.SkipWorkThrottle = value,
                            out bool sharedWant,
                            out bool writeAttempted,
                            out string failure);
                        if (!synchronized)
                            throw new InvalidOperationException(failure);

                        string action = writeAttempted ? "reconciled" : "no-op";
                        try
                        {
                            log.LogInfo(
                                $"[throttle] {action}: owner={owner} want={want}, sharedWant={sharedWant}, owners={owners.Count}");
                        }
                        catch
                        {
                            // Diagnostic logging does not change the synchronization result.
                        }
                        return true;
                    }
                }
                catch (Exception e)
                {
                    SafeLogWarning($"[throttle] Could not set Player.SkipWorkThrottle: {e.Message}");
                    return false;
                }
            }

            internal static bool HasOwner(string owner)
            {
                try
                {
                    Dictionary<string, bool> owners = GetOwners();
                    lock (owners)
                        return owners.ContainsKey(owner);
                }
                catch
                {
                    return true;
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

        private static void ReconcileAutoInternalClampPatch(string reason)
        {
            float speedCap = Clamp(AutoInternalSpeedCap.Value, AutoInternalSpeedCap_Default, AutoInternalSpeedCap_Max);
            float intervalFloor = Clamp(AutoInternalWorkIntervalFloor.Value, 0.001f, AutoInternalWorkIntervalFloor_Default);
            bool want = RuntimeFeaturePolicy.ShouldApplyAutoNativeClamp(
                Enabled.Value,
                EnableAutoInternalClampPatch.Value,
                RespectAntiCheatCap.Value);
            bool fallbackMayRun = RuntimeFeaturePolicy.ShouldUseAutoFieldFallback(
                Enabled.Value,
                EnableAutoMovementBoost.Value,
                autoNativeClampActive: false);

            if (!want && !fallbackMayRun && _autoInternalClampPatches == null)
            {
                _autoInternalClampPatchActive = false;
                return;
            }

            if (!TryEnsureNativePatchSets())
            {
                _autoInternalClampPatchActive = false;
                return;
            }

            NativeFloatPatchSetResult result = want
                ? _autoInternalClampPatches!.Reconcile(true, speedCap, intervalFloor)
                : fallbackMayRun
                    ? _autoInternalClampPatches!.InspectForExternalValues()
                    : _autoInternalClampPatches!.Reconcile(false);
            _autoInternalClampPatchActive = result.Active;
            LogNativePatchResult("auto-internal", reason, result);
            if (want && !result.Active)
                Log.LogWarning("[auto-internal] Native clamp pair is inactive; using the managed auto-field fallback.");
        }

        private static void ReconcileMovementSpeedCapPatch(string reason)
        {
            float cap = Clamp(MaxMovementSpeedCap.Value, MovementSpeed_AntiCheatMax, MaxMovementSpeedCap_Max);
            bool want = RuntimeFeaturePolicy.ShouldApplyMovementNativeCap(
                Enabled.Value,
                RespectAntiCheatCap.Value,
                cap,
                MovementSpeed_AntiCheatMax);

            if (!want && _movementSpeedCapPatch == null)
            {
                _movementSpeedCapPatchActive = false;
                _movementSpeedCapPatchUncertain = false;
                _movementSpeedCapVerifiedActive = false;
                return;
            }
            if (!TryEnsureNativePatchSets())
            {
                _movementSpeedCapPatchActive = false;
                _movementSpeedCapPatchUncertain = false;
                _movementSpeedCapVerifiedActive = false;
                return;
            }

            NativeFloatPatchSetResult result = _movementSpeedCapPatch!.Reconcile(want, cap);
            _movementSpeedCapPatchActive = result.Active;
            _movementSpeedCapPatchUncertain = result.Uncertain;
            _movementSpeedCapVerifiedActive = want && result.Success && result.Active && !result.Uncertain;
            LogNativePatchResult("move-cap", reason, result);
        }

        private static bool TryEnsureNativePatchSets()
        {
            if (_nativeFloatMemory != null && _autoInternalClampPatches != null && _movementSpeedCapPatch != null)
                return true;

            try
            {
                if (_verifiedNativeModule == null)
                {
                    Log.LogWarning("[native-patch] No verified GameAssembly.dll module is available.");
                    return false;
                }

                VerifiedNativeModule module = _verifiedNativeModule.Value;
                _nativeFloatMemory = new ProcessNativeFloatMemory(module.BaseAddress, module.ModuleSize);

                _autoInternalClampPatches = new NativeFloatPatchSet(
                    _nativeFloatMemory,
                    new NativeFloatPatchTarget(
                        GameAssembly_AutoSpeedCap_Rva,
                        AutoInternalSpeedCap_Default,
                        "auto speed cap"),
                    new NativeFloatPatchTarget(
                        GameAssembly_AutoWorkIntervalFloor_Rva,
                        AutoInternalWorkIntervalFloor_Default,
                        "auto work interval floor"));
                _movementSpeedCapPatch = new NativeFloatPatchSet(
                    _nativeFloatMemory,
                    new NativeFloatPatchTarget(
                        GameAssembly_MaxAbsoluteSpeed_Rva,
                        MovementSpeed_AntiCheatMax,
                        "max player speed"));
                return true;
            }
            catch (Exception error)
            {
                _nativeFloatMemory = null;
                _autoInternalClampPatches = null;
                _movementSpeedCapPatch = null;
                Log.LogWarning($"[native-patch] Could not initialize GameAssembly.dll access: {error.Message}");
                return false;
            }
        }

        private static void LogNativePatchResult(string prefix, string reason, NativeFloatPatchSetResult result)
        {
            string message = $"[{prefix}] {reason}: active={result.Active}, uncertain={result.Uncertain}. {result.Message}";
            if (result.Success) Log.LogInfo(message);
            else Log.LogWarning(message);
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

        private static void PrepareRuntimeCapabilities()
        {
            _verifiedNativeModule = null;
            try
            {
                if (!TryFindNativeModule("GameAssembly.dll", out VerifiedNativeModule module, out string moduleFailure))
                {
                    Log.LogWarning(
                        "[compatibility] Native RVA patches are unavailable: " + moduleFailure +
                        ". Managed features will continue.");
                    return;
                }

                string? gameRoot = Path.GetDirectoryName(module.FilePath);
                if (string.IsNullOrEmpty(gameRoot))
                {
                    Log.LogWarning(
                        "[compatibility] Native RVA patches are unavailable because the game root could not be determined. " +
                        "Managed features will continue.");
                    return;
                }

                string metadataPath = Path.Combine(
                    gameRoot,
                    "FarmTogether2_Data",
                    "il2cpp_data",
                    "Metadata",
                    "global-metadata.dat");
                RuntimeCompatibilityResult result = RuntimeCompatibilityVerifier.Verify(
                    new Sha256FileHashSource(),
                    module.FilePath,
                    ExpectedGameAssemblySha256,
                    metadataPath,
                    ExpectedGlobalMetadataSha256);
                if (!result.Compatible)
                {
                    Log.LogWarning(
                        "[compatibility] Native RVA patches are unavailable: " + result.Message +
                        ". Managed features will continue.");
                    return;
                }

                _verifiedNativeModule = module;
                Log.LogInfo("[compatibility] " + result.Message);
            }
            catch (Exception error)
            {
                _verifiedNativeModule = null;
                Log.LogWarning(
                    "[compatibility] Native RVA patches are unavailable because runtime verification failed: " +
                    error.GetType().Name + ": " + error.Message + ". Managed features will continue.");
            }
        }

        private static bool TryFindNativeModule(
            string moduleName,
            out VerifiedNativeModule descriptor,
            out string failure)
        {
            using Process process = Process.GetCurrentProcess();
            foreach (ProcessModule module in process.Modules)
            {
                if (!string.Equals(module.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (module.BaseAddress == IntPtr.Zero || module.ModuleMemorySize <= 0 || string.IsNullOrWhiteSpace(module.FileName))
                {
                    descriptor = default;
                    failure = "GameAssembly.dll module metadata is incomplete.";
                    return false;
                }

                descriptor = new VerifiedNativeModule(module.BaseAddress, module.ModuleMemorySize, module.FileName);
                failure = string.Empty;
                return true;
            }

            descriptor = default;
            failure = "GameAssembly.dll is not loaded.";
            return false;
        }

        private sealed class Sha256FileHashSource : IRuntimeHashSource
        {
            public bool TryGetSha256(string path, out string sha256, out string failure)
            {
                try
                {
                    using FileStream stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using SHA256 algorithm = SHA256.Create();
                    sha256 = Convert.ToHexString(algorithm.ComputeHash(stream)).ToLowerInvariant();
                    failure = string.Empty;
                    return true;
                }
                catch (Exception error)
                {
                    sha256 = string.Empty;
                    failure = error.Message;
                    return false;
                }
            }
        }

        private readonly struct VerifiedNativeModule
        {
            internal VerifiedNativeModule(IntPtr baseAddress, int moduleSize, string filePath)
            {
                BaseAddress = baseAddress;
                ModuleSize = moduleSize;
                FilePath = filePath;
            }

            internal IntPtr BaseAddress { get; }
            internal int ModuleSize { get; }
            internal string FilePath { get; }
        }

        private sealed class ProcessNativeFloatMemory : INativeFloatMemory
        {
            private readonly IntPtr _moduleBase;
            private readonly int _moduleSize;
            private readonly Dictionary<int, uint> _uncertainProtections = new Dictionary<int, uint>();

            internal ProcessNativeFloatMemory(IntPtr moduleBase, int moduleSize)
            {
                if (moduleBase == IntPtr.Zero) throw new ArgumentException("Module base cannot be zero.", nameof(moduleBase));
                if (moduleSize <= 0) throw new ArgumentOutOfRangeException(nameof(moduleSize));
                _moduleBase = moduleBase;
                _moduleSize = moduleSize;
            }

            public bool ProtectionUncertain => _uncertainProtections.Count != 0;

            public bool IsRangeValid(int rva, int byteCount)
            {
                return rva >= 0 && byteCount >= 0 && (long)rva + byteCount <= _moduleSize;
            }

            public bool TryRecoverProtection(out string failure)
            {
                if (_uncertainProtections.Count == 0)
                {
                    failure = string.Empty;
                    return true;
                }

                var failed = new List<string>();
                var pending = new List<KeyValuePair<int, uint>>(_uncertainProtections);
                foreach (KeyValuePair<int, uint> entry in pending)
                {
                    IntPtr address = IntPtr.Add(_moduleBase, entry.Key);
                    if (VirtualProtect(address, (UIntPtr)sizeof(float), entry.Value, out _))
                        _uncertainProtections.Remove(entry.Key);
                    else
                        failed.Add($"RVA 0x{entry.Key:X} (Win32 {Marshal.GetLastWin32Error()})");
                }

                failure = failed.Count == 0
                    ? string.Empty
                    : "could not restore original protection for " + string.Join(", ", failed);
                return failed.Count == 0;
            }

            public float Read(int rva)
            {
                AssertRange(rva);
                byte[] bytes = new byte[sizeof(float)];
                Marshal.Copy(IntPtr.Add(_moduleBase, rva), bytes, 0, bytes.Length);
                return BitConverter.ToSingle(bytes, 0);
            }

            public void Write(int rva, float value)
            {
                AssertRange(rva);
                if (ProtectionUncertain && !TryRecoverProtection(out string recoveryFailure))
                    throw new InvalidOperationException("Native memory protection is still uncertain: " + recoveryFailure);

                IntPtr address = IntPtr.Add(_moduleBase, rva);
                byte[] bytes = BitConverter.GetBytes(value);
                if (!VirtualProtect(address, (UIntPtr)bytes.Length, PageExecuteReadWrite, out uint oldProtect))
                {
                    throw new InvalidOperationException(
                        $"VirtualProtect failed at RVA 0x{rva:X} (Win32 {Marshal.GetLastWin32Error()}).");
                }

                Exception? writeFailure = null;
                try
                {
                    Marshal.Copy(bytes, 0, address, bytes.Length);
                }
                catch (Exception error)
                {
                    writeFailure = error;
                }

                if (!VirtualProtect(address, (UIntPtr)bytes.Length, oldProtect, out _))
                {
                    _uncertainProtections[rva] = oldProtect;
                    var protectionFailure = new InvalidOperationException(
                        $"Could not restore memory protection at RVA 0x{rva:X} (Win32 {Marshal.GetLastWin32Error()}).");
                    if (writeFailure != null)
                        throw new AggregateException("Native write and protection restoration failed.", writeFailure, protectionFailure);
                    throw protectionFailure;
                }

                if (writeFailure != null)
                    throw new InvalidOperationException($"Native write failed at RVA 0x{rva:X}.", writeFailure);
            }

            private void AssertRange(int rva)
            {
                if (!IsRangeValid(rva, sizeof(float)))
                    throw new ArgumentOutOfRangeException(nameof(rva), $"RVA 0x{rva:X} is outside GameAssembly.dll.");
            }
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

        private bool InstallHarmonyPatchesTransactional()
        {
            if (!TryResolveHarmonyPatches(out List<ResolvedHarmonyPatch> patches))
                return false;

            if (!RemoveOwnedHarmonyPatchesAndVerify("pre-clean"))
                return false;

            try
            {
                foreach (ResolvedHarmonyPatch patch in patches)
                {
                    _harmony.Patch(
                        patch.Target,
                        prefix: patch.Prefix == null ? null : new HarmonyMethod(patch.Prefix),
                        postfix: patch.Postfix == null ? null : new HarmonyMethod(patch.Postfix));
                }

                foreach (ResolvedHarmonyPatch patch in patches)
                {
                    if (!HasExpectedOwnedPatch(patch))
                        throw new InvalidOperationException("Harmony verification failed for " + patch.Label + ".");
                }

                int expectedCallbacks = 0;
                foreach (ResolvedHarmonyPatch patch in patches)
                {
                    if (patch.Prefix != null) expectedCallbacks++;
                    if (patch.Postfix != null) expectedCallbacks++;
                }
                int actualCallbacks = CountOwnedHarmonyCallbacks();
                if (actualCallbacks != expectedCallbacks)
                {
                    throw new InvalidOperationException(
                        $"Harmony owner verification expected {expectedCallbacks} callbacks but found {actualCallbacks}.");
                }

                Log.LogInfo($"Harmony transaction installed and verified {actualCallbacks} required callbacks.");
                return true;
            }
            catch (Exception error)
            {
                Log.LogError("Required Harmony transaction failed: " + error);
                if (!RemoveOwnedHarmonyPatchesAndVerify("failed-install cleanup"))
                    Log.LogError("Harmony cleanup after failed installation left owner residue.");
                return false;
            }
        }

        private static bool TryResolveHarmonyPatches(out List<ResolvedHarmonyPatch> resolved)
        {
            var specs = new List<HarmonyPatchSpec>
            {
                new HarmonyPatchSpec(typeof(LocalPlayer), "Update", typeof(LocalPlayerStateCache_Patch), null, nameof(LocalPlayerStateCache_Patch.Postfix)),
                new HarmonyPatchSpec(typeof(GameGlobals.Game), "TractorWorkSpeed", typeof(TractorWorkSpeed_Patch), null, nameof(TractorWorkSpeed_Patch.Postfix)),
                new HarmonyPatchSpec(typeof(GameGlobals.Game), "TractorWorkInterval", typeof(TractorWorkInterval_Patch), null, nameof(TractorWorkInterval_Patch.Postfix)),
                new HarmonyPatchSpec(typeof(Player), "CheckWorkThrottle", typeof(WorkThrottle_Patch), null, nameof(WorkThrottle_Patch.Postfix)),
                new HarmonyPatchSpec(typeof(LocalPlayer), "updateCharacterControllerParameters", typeof(CharacterControllerSpeed_Patch), null, nameof(CharacterControllerSpeed_Patch.Postfix)),
                new HarmonyPatchSpec(typeof(LocalPlayer), "Update", typeof(AutoTractorMovement_Patch), nameof(AutoTractorMovement_Patch.Prefix), nameof(AutoTractorMovement_Patch.Postfix)),
                new HarmonyPatchSpec(typeof(LocalPlayer), "Update", typeof(AutoTractorDiagnostics_Patch), null, nameof(AutoTractorDiagnostics_Patch.Postfix)),
                new HarmonyPatchSpec(typeof(LocalPlayer), "StartAutoTractor", typeof(AutoTractorStart_Patch), null, nameof(AutoTractorStart_Patch.Postfix)),
                new HarmonyPatchSpec(typeof(LocalPlayer), "DidPerformWork", typeof(AutoTractorDidPerformWork_Patch), null, nameof(AutoTractorDidPerformWork_Patch.Postfix)),
                new HarmonyPatchSpec(typeof(LocalPlayer), "ReDoAutoTractor", typeof(AutoTractorRedo_Patch), null, nameof(AutoTractorRedo_Patch.Postfix))
            };

            if (EnableManualPhysicalMovementBoost.Value)
            {
                specs.Add(new HarmonyPatchSpec(typeof(MilkCharacterController), "updateMovement", typeof(ManualMovementVelocity_Patch), null, nameof(ManualMovementVelocity_Patch.Postfix)));
            }

            resolved = new List<ResolvedHarmonyPatch>(specs.Count);
            foreach (HarmonyPatchSpec spec in specs)
            {
                MethodInfo? target = FindMethod(spec.TargetType, spec.TargetName);
                MethodInfo? prefix = spec.PrefixName == null ? null : AccessTools.Method(spec.PatchType, spec.PrefixName);
                MethodInfo? postfix = spec.PostfixName == null ? null : AccessTools.Method(spec.PatchType, spec.PostfixName);
                if (target == null || (spec.PrefixName != null && prefix == null) || (spec.PostfixName != null && postfix == null))
                {
                    Log.LogError(
                        $"Required Harmony method resolution failed: {spec.TargetType.FullName}.{spec.TargetName} -> " +
                        $"{spec.PatchType.FullName}.{spec.PrefixName ?? spec.PostfixName}.");
                    resolved.Clear();
                    return false;
                }

                resolved.Add(new ResolvedHarmonyPatch(
                    target,
                    prefix,
                    postfix,
                    $"{spec.TargetType.Name}.{target.Name}/{spec.PatchType.Name}"));
            }

            return true;
        }

        private bool RemoveOwnedHarmonyPatchesAndVerify(string reason)
        {
            try
            {
                _harmony.UnpatchSelf();
                if (CountOwnedHarmonyCallbacks() != 0)
                {
                    Log.LogError($"Harmony {reason} verification found callbacks still owned by {MyPluginInfo.PLUGIN_GUID}.");
                    return false;
                }
                return true;
            }
            catch (Exception error)
            {
                Log.LogError($"Harmony {reason} failed: {error}");
                return false;
            }
        }

        private static bool HasExpectedOwnedPatch(ResolvedHarmonyPatch expected)
        {
            Patches? info = Harmony.GetPatchInfo(expected.Target);
            if (info == null)
                return false;
            if (expected.Prefix != null && !ContainsOwnedPatch(info.Prefixes, expected.Prefix))
                return false;
            if (expected.Postfix != null && !ContainsOwnedPatch(info.Postfixes, expected.Postfix))
                return false;
            return true;
        }

        private static bool ContainsOwnedPatch(IEnumerable<Patch> patches, MethodInfo expected)
        {
            foreach (Patch patch in patches)
            {
                if (string.Equals(patch.owner, MyPluginInfo.PLUGIN_GUID, StringComparison.Ordinal) &&
                    patch.PatchMethod == expected)
                    return true;
            }
            return false;
        }

        private static int CountOwnedHarmonyCallbacks()
        {
            int count = 0;
            foreach (MethodBase target in Harmony.GetAllPatchedMethods())
            {
                Patches? info = Harmony.GetPatchInfo(target);
                if (info == null) continue;
                count += CountOwnedPatches(info.Prefixes);
                count += CountOwnedPatches(info.Postfixes);
                count += CountOwnedPatches(info.Transpilers);
                count += CountOwnedPatches(info.Finalizers);
                count += CountOwnedPatches(info.ILManipulators);
            }
            return count;
        }

        private static int CountOwnedPatches(IEnumerable<Patch> patches)
        {
            int count = 0;
            foreach (Patch patch in patches)
            {
                if (string.Equals(patch.owner, MyPluginInfo.PLUGIN_GUID, StringComparison.Ordinal))
                    count++;
            }
            return count;
        }

        private readonly struct HarmonyPatchSpec
        {
            internal HarmonyPatchSpec(Type targetType, string targetName, Type patchType, string? prefixName, string? postfixName)
            {
                TargetType = targetType;
                TargetName = targetName;
                PatchType = patchType;
                PrefixName = prefixName;
                PostfixName = postfixName;
            }

            internal Type TargetType { get; }
            internal string TargetName { get; }
            internal Type PatchType { get; }
            internal string? PrefixName { get; }
            internal string? PostfixName { get; }
        }

        private readonly struct ResolvedHarmonyPatch
        {
            internal ResolvedHarmonyPatch(MethodInfo target, MethodInfo? prefix, MethodInfo? postfix, string label)
            {
                Target = target;
                Prefix = prefix;
                Postfix = postfix;
                Label = label;
            }

            internal MethodInfo Target { get; }
            internal MethodInfo? Prefix { get; }
            internal MethodInfo? Postfix { get; }
            internal string Label { get; }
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
                LocalModeLatch.Observe(
                    usingVehicle,
                    state == Player.PlayerState.AutoTractor,
                    IsWorkGestureState(state));
            }
            catch (Exception e)
            {
                if (DebugLog.Value) Log.LogWarning($"[state-cache] Could not read local player state: {e.Message}");
            }
        }

        internal static SpeedMode CurrentMode()
        {
            switch (LocalModeLatch.Mode)
            {
                case TractorRuntimeMode.AutoTractor: return SpeedMode.AutoTractor;
                case TractorRuntimeMode.ManualTractor: return SpeedMode.ManualTractor;
                default: return SpeedMode.Walk;
            }
        }

        internal static ConfigEntry<float> MultiplierEntryFor(SpeedMode mode)
        {
            switch (mode)
            {
                case SpeedMode.AutoTractor: return AutoTractorMultiplier;
                case SpeedMode.ManualTractor: return ManualTractorMultiplier;
                default: return WalkSpeedMultiplier;
            }
        }

        // Movement multiplier for the local player based on its CURRENT mode. Routed through
        // CurrentMode() (the auto-tractor latch) rather than the live player.State, because the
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
                case SpeedMode.AutoTractor: return ClampMultiplier(AutoTractorMultiplier.Value);
                case SpeedMode.ManualTractor: return ClampMultiplier(ManualTractorMultiplier.Value);
                default: return ClampMultiplier(WalkSpeedMultiplier.Value);
            }
        }

        // Work multiplier (plow/seed/harvest). TractorWorkSpeed/Interval only run for a tractor,
        // so the only distinction that matters is auto vs manual — taken from the latched auto flag
        // so the work-gesture frames are not misread as manual.
        internal static float CurrentWorkMultiplier()
        {
            if (!Enabled.Value) return 1.0f;
            return LocalModeLatch.Mode == TractorRuntimeMode.AutoTractor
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
        private static readonly Dictionary<int, MilkCharacterController> _walkingSpeedControllers = new Dictionary<int, MilkCharacterController>();

        internal static void ApplyControllerMovementBoost(Player player, string source)
        {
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
                float multiplier = Enabled.Value && EnableMovementBoost.Value
                    ? MovementMultiplierFor(player)
                    : 1.0f;
                if (multiplier <= 1.0f)
                {
                    // Not boosting this frame: ensure no stale boosted value is left in the field, and drop
                    // our marker so next frame re-reads the live value as the base.
                    if (Math.Abs(live - baseSpeed) > 0.001f) controller.WalkingSpeed = baseSpeed;
                    _lastWrittenWalkingSpeed.Remove(id);
                    _baseWalkingSpeed.Remove(id);
                    _walkingSpeedControllers.Remove(id);
                    return;
                }

                float after = baseSpeed * multiplier;

                // The character controller hard-caps EFFECTIVE velocity at the game's MaxAbsolutePlayerSpeed.
                // Setting WalkingSpeed far above the cap makes the controller stutter/stall (manual x10 ->
                // WalkingSpeed 55 -> velocity bounced 0..7.5). So clamp the setpoint to the LIVE cap: vanilla
                // 7.7 in anti-cheat mode, or the RVA-raised MaxMovementSpeedCap when solo (so walk/manual can
                // actually exceed 7.7 when the reconciled native movement-cap patch lifted the limit to match).
                float normalizedConfiguredCap = Clamp(
                    MaxMovementSpeedCap.Value,
                    MovementSpeed_AntiCheatMax,
                    MaxMovementSpeedCap_Max);
                float moveCap = !RespectAntiCheatCap.Value && _movementSpeedCapVerifiedActive
                    ? normalizedConfiguredCap
                    : MovementSpeed_AntiCheatMax;
                if (after > moveCap)
                    after = moveCap;

                _lastWrittenWalkingSpeed[id] = after;
                _walkingSpeedControllers[id] = controller;
                controller.WalkingSpeed = after;

                if (DebugLog.Value &&
                    MovementDebugLogThrottle.ShouldLog(source, Time.realtimeSinceStartup, 1f))
                {
                    Log.LogInfo($"[move] {source} ({CurrentMode()}): base {baseSpeed:F2} x{multiplier} -> {after:F2}");
                }
            }
            catch (Exception e)
            {
                SafeLogCallbackFailure(nameof(ApplyControllerMovementBoost), e);
            }
        }

        internal static void BoostManualVehicleMovementVelocity(MilkCharacterController controller, ref Vector3 velocity)
        {
            if (controller == null ||
                !RuntimeFeaturePolicy.ShouldApplyManualPhysicalBoost(
                    Enabled.Value,
                    EnableMovementBoost.Value,
                    EnableManualPhysicalMovementBoost.Value,
                    LocalModeLatch.Mode))
                return;

            try
            {
                Player player = controller.GetComponentInParent<Player>();
                if (player == null || player.IsRemote || !player.UsingVehicle ||
                    player.State == Player.PlayerState.AutoTractor)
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

        internal static void ApplyAutoTractorOverrideVelocity(LocalPlayer player)
        {
            if (player == null || player.IsRemote || player.State != Player.PlayerState.AutoTractor ||
                !RuntimeFeaturePolicy.ShouldApplyAutoPhysicalBoost(
                    Enabled.Value,
                    EnableAutoMovementBoost.Value,
                    EnableAutoPhysicalMovementBoost.Value))
                return;

            try
            {
                MilkCharacterController controller = player.Controller;
                if (controller == null) return;

                float multiplier = AutoMultiplier();
                if (multiplier <= 1.0f) return;

                if (!RespectAntiCheatCap.Value)
                    TryOwnLimitTractorSpeedDisabled(player);

                Vector3 velocity = controller.OverrideVelocity;
                float before = new Vector2(velocity.x, velocity.z).magnitude;
                if (before <= 0.001f) return;

                float desired = before * multiplier;
                NumericMember speedMember = _autoTractorSpeedMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeed");
                if (speedMember.Resolved)
                {
                    float fieldSpeed = Math.Abs(speedMember.GetFloat(player));
                    if (fieldSpeed > 0.001f)
                    {
                        // The field fallback already multiplies this value. With the native clamp
                        // active the fallback is intentionally disabled, so multiply it here.
                        desired = _autoInternalClampPatchActive
                            ? fieldSpeed * multiplier
                            : fieldSpeed;
                    }
                }

                float cap = Math.Max(0f, AutoPhysicalSpeedCap.Value);
                if (RespectAntiCheatCap.Value)
                    desired = Math.Min(desired, MovementSpeed_AntiCheatMax);
                else if (cap > 0f)
                    desired = Math.Min(desired, cap);

                if (desired <= before + 0.001f) return;

                float scale = desired / before;
                velocity.x *= scale;
                velocity.z *= scale;
                _overrideVelocitySetter ??= AccessTools.PropertySetter(
                    typeof(MilkCharacterController),
                    nameof(MilkCharacterController.OverrideVelocity));
                if (_overrideVelocitySetter == null)
                {
                    if (!_warnedAutoOverrideVelocitySetter)
                    {
                        _warnedAutoOverrideVelocitySetter = true;
                        Log.LogWarning(
                            "[auto-override] MilkCharacterController.OverrideVelocity setter was not found; " +
                            "actual auto movement boost is unavailable.");
                    }
                    return;
                }

                _overrideVelocitySetter.Invoke(controller, new object[] { velocity });

                Vector3 applied = controller.OverrideVelocity;
                float after = new Vector2(applied.x, applied.z).magnitude;

                if (DebugLog.Value && before > 0.001f && Time.realtimeSinceStartup - _lastAutoVelocityDebugLog > 1f)
                {
                    _lastAutoVelocityDebugLog = Time.realtimeSinceStartup;
                    Log.LogInfo($"[auto-override] {before:F2} -> {after:F2} (requested {desired:F2})");
                }
            }
            catch (Exception e)
            {
                if (DebugLog.Value) Log.LogWarning($"[auto-override] Could not apply actual auto speed: {e.Message}");
            }
        }

        internal static void ApplyAutoTractorMovementBoost(LocalPlayer player, string source)
        {
            try
            {
                if (player == null || player.IsRemote) return;

                int playerId = player.GetInstanceID();
                bool shouldBoost = RuntimeFeaturePolicy.ShouldUseAutoFieldFallback(
                    Enabled.Value,
                    EnableAutoMovementBoost.Value,
                    _autoInternalClampPatchActive) &&
                    LocalModeLatch.Mode == TractorRuntimeMode.AutoTractor &&
                    !AutoSpeedPairs.IsUncertain(playerId);
                float multiplier = shouldBoost ? AutoMultiplier() : 1.0f;
                if (multiplier <= 1.0f)
                    shouldBoost = false;
                if (!shouldBoost && !AutoSpeedPairs.Contains(playerId))
                    return;

                NumericMember speedMember = _autoTractorSpeedMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeed");
                NumericMember speedLerpMember = _autoTractorSpeedLerpMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeedLerp");
                if (!speedMember.Resolved || !speedLerpMember.Resolved)
                {
                    WarnAutoMovementFieldsOnce("auto speed fields not found");
                    return;
                }

                float speed = speedMember.GetFloat(player);
                float speedLerp = speedLerpMember.GetFloat(player);
                var live = new FloatPair(speed, speedLerp);
                if (!shouldBoost)
                {
                    if (!AutoSpeedPairs.TryPlanRestore(playerId, live, out FloatPair restore))
                        return;
                    FloatPairTransactionResult restoreResult = FloatPairTransaction.TryWrite(
                        live,
                        restore,
                        value => speedMember.SetFloat(player, value),
                        value => speedLerpMember.SetFloat(player, value));
                    if (!restoreResult.Success)
                    {
                        if (!restoreResult.RollbackSucceeded)
                            AutoSpeedPairs.MarkUncertain(playerId);
                        Log.LogWarning("[auto-move] Managed pair restore failed: " + restoreResult.Message);
                        return;
                    }
                    AutoSpeedPairs.CommitRestore(playerId);
                    AutoSpeedPlayers.Remove(playerId);
                    return;
                }

                if (!RespectAntiCheatCap.Value)
                    TryOwnLimitTractorSpeedDisabled(player);

                bool hadState = AutoSpeedPairs.Contains(playerId);
                FloatPairPlan plan = AutoSpeedPairs.PlanBoost(playerId, live);
                float boostedSpeed = BoostAutoSpeedValue(plan.StableBase.First, multiplier);
                float boostedSpeedLerp = BoostAutoSpeedLerpValue(plan.StableBase.Second, multiplier, boostedSpeed);
                var boosted = new FloatPair(boostedSpeed, boostedSpeedLerp);

                AutoSpeedPlayers[playerId] = player;
                FloatPairTransactionResult writeResult = FloatPairTransaction.TryWrite(
                    live,
                    boosted,
                    value => speedMember.SetFloat(player, value),
                    value => speedLerpMember.SetFloat(player, value));
                if (!writeResult.Success)
                {
                    if (!writeResult.RollbackSucceeded)
                        AutoSpeedPairs.MarkUncertain(playerId, plan.StableBase, boosted);
                    else if (!hadState)
                        AutoSpeedPlayers.Remove(playerId);
                    Log.LogWarning("[auto-move] Managed pair write failed: " + writeResult.Message);
                    return;
                }
                AutoSpeedPairs.CommitBoost(playerId, plan.StableBase, boosted);

                if (DebugLog.Value && Time.realtimeSinceStartup - _lastAutoMovementDebugLog > 1f)
                {
                    _lastAutoMovementDebugLog = Time.realtimeSinceStartup;
                    Log.LogInfo($"[auto-move] {source}: speed {plan.StableBase.First:F2}->{boostedSpeed:F2}, " +
                                $"lerp {plan.StableBase.Second:F2}->{boostedSpeedLerp:F2}");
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

        private static void WarnAutoMovementFieldsOnce(string reason)
        {
            if (_warnedAutoMovementFields) return;
            _warnedAutoMovementFields = true;
            SafeLogWarning($"[auto-move] Could not boost auto-tractor movement: {reason}");
        }

        internal static void LogAutoTractorDiagnostics(LocalPlayer player)
        {
            try
            {
                if (!DebugLog.Value || player == null || player.IsRemote ||
                    player.State != Player.PlayerState.AutoTractor)
                {
                    return;
                }
                if (Time.realtimeSinceStartup - _lastAutoDiagnosticsLog < 1f)
                    return;

                NumericMember speedMember = _autoTractorSpeedMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeed");
                NumericMember speedLerpMember = _autoTractorSpeedLerpMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeedLerp");
                float speed = !speedMember.Resolved
                    ? 0f
                    : speedMember.GetFloat(player);
                float speedLerp = !speedLerpMember.Resolved
                    ? 0f
                    : speedLerpMember.GetFloat(player);

                Vector3 overrideVelocity = player.Controller == null ? Vector3.zero : player.Controller.OverrideVelocity;
                Vector3 currentVelocity = player.Controller == null ? Vector3.zero : player.Controller.CurrentVelocity;
                float horizontal = new Vector2(overrideVelocity.x, overrideVelocity.z).magnitude;
                float currentHorizontal = new Vector2(currentVelocity.x, currentVelocity.z).magnitude;

                _lastAutoDiagnosticsLog = Time.realtimeSinceStartup;
                Log.LogInfo($"[auto-diag] speed={speed:F2}, speedLerp={speedLerp:F2}, " +
                            $"overrideVelocity={horizontal:F2}, currentVelocity={currentHorizontal:F2}, " +
                            $"internalCap={AutoInternalSpeedCap.Value:F2}, intervalFloor={AutoInternalWorkIntervalFloor.Value:F3}");
            }
            catch (Exception e)
            {
                SafeLogCallbackFailure(nameof(LogAutoTractorDiagnostics), e);
            }
        }

        internal static void LogManualTractorDiagnostics(LocalPlayer player)
        {
            try
            {
                if (!DebugLog.Value || player == null || player.IsRemote ||
                    player.State == Player.PlayerState.AutoTractor)
                {
                    return;
                }
                if (Time.realtimeSinceStartup - _lastManualDiagnosticsLog < 1f)
                    return;

                MilkCharacterController controller = player.Controller;
                if (controller == null) return;

                Vector3 currentVelocity = controller.CurrentVelocity;
                Vector3 walkVelocity = controller.WalkVelocity;
                float currentHorizontal = new Vector2(currentVelocity.x, currentVelocity.z).magnitude;
                float walkHorizontal = new Vector2(walkVelocity.x, walkVelocity.z).magnitude;

                _lastManualDiagnosticsLog = Time.realtimeSinceStartup;
                string mode = player.UsingVehicle ? "manual" : "walk";
                Log.LogInfo($"[movement-diag] mode={mode}, walking={controller.WalkingSpeed:F2}, " +
                            $"walkVelocity={walkHorizontal:F2}, currentVelocity={currentHorizontal:F2}");
            }
            catch (Exception e)
            {
                SafeLogCallbackFailure(nameof(LogManualTractorDiagnostics), e);
            }
        }

        internal static void TryShortenAutoTractorStop(LocalPlayer player, string source)
        {
            if (!RuntimeFeaturePolicy.ShouldApplyAutoStopBoost(
                    Enabled.Value,
                    EnableAutoStopBoost.Value,
                    RespectAntiCheatCap.Value))
                return;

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
                if (OwnedAutoStops.TryGetValue(playerId, out OwnedAutoStopState previous))
                {
                    if (Math.Abs(currentStart - previous.LastWritten) < 0.0001)
                        return;
                    OwnedAutoStops.Remove(playerId);
                }

                double savedWait = AutoTractorMinimumStopTime - (AutoTractorMinimumStopTime / multiplier);
                double adjustedStart = currentStart - savedWait;
                OwnedAutoStops[playerId] = new OwnedAutoStopState(player, currentStart, adjustedStart);
                startTimeMember.SetDouble(player, adjustedStart);
                double verified = startTimeMember.GetDouble(player);
                if (Math.Abs(verified - adjustedStart) >= 0.0001)
                    throw new InvalidOperationException("autoTractorStartTime write verification failed");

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
            SafeLogWarning($"[auto] Could not shorten auto-tractor stop time: {reason}");
        }

        private static bool ReconcileManagedOwnership()
        {
            bool restoreWalkingSpeed =
                !Enabled.Value || !EnableMovementBoost.Value || !_movementSpeedCapVerifiedActive;
            bool walkingSpeedSynchronized = !restoreWalkingSpeed || RestoreOwnedWalkingSpeeds();
            if (!walkingSpeedSynchronized)
                Log.LogWarning("[managed-restore] WalkingSpeed cleanup is incomplete.");

            bool fallbackWanted = RuntimeFeaturePolicy.ShouldUseAutoFieldFallback(
                Enabled.Value,
                EnableAutoMovementBoost.Value,
                _autoInternalClampPatchActive);
            bool autoSpeedPairsSynchronized = fallbackWanted || RestoreOwnedAutoSpeedPairs();
            if (!autoSpeedPairsSynchronized)
                Log.LogWarning("[managed-restore] Auto speed-pair cleanup is incomplete.");

            bool limitOverrideWanted = Enabled.Value && !RespectAntiCheatCap.Value &&
                EnableAutoMovementBoost.Value &&
                (!_autoInternalClampPatchActive || EnableAutoPhysicalMovementBoost.Value);
            bool limitTractorSpeedSynchronized =
                limitOverrideWanted || RestoreOwnedLimitTractorSpeedValues();
            if (!limitTractorSpeedSynchronized)
                Log.LogWarning("[managed-restore] limitTractorSpeed cleanup is incomplete.");

            bool autoStopWanted = RuntimeFeaturePolicy.ShouldApplyAutoStopBoost(
                Enabled.Value,
                EnableAutoStopBoost.Value,
                RespectAntiCheatCap.Value);
            bool autoStopSynchronized = autoStopWanted || RestoreOwnedAutoStopValues();
            if (!autoStopSynchronized)
                Log.LogWarning("[managed-restore] autoTractorStartTime cleanup is incomplete.");

            return new ManagedOwnershipReconcileResult(
                walkingSpeedSynchronized,
                autoSpeedPairsSynchronized,
                limitTractorSpeedSynchronized,
                autoStopSynchronized).Succeeded;
        }

        private static bool RestoreOwnedWalkingSpeeds()
        {
            bool success = true;
            var ids = new List<int>(_walkingSpeedControllers.Keys);
            foreach (int id in ids)
            {
                try
                {
                    MilkCharacterController controller = _walkingSpeedControllers[id];
                    if (controller == null ||
                        !_lastWrittenWalkingSpeed.TryGetValue(id, out float lastWritten) ||
                        !_baseWalkingSpeed.TryGetValue(id, out float stableBase))
                    {
                        RemoveWalkingSpeedOwnership(id);
                        continue;
                    }

                    float current = controller.WalkingSpeed;
                    if (Math.Abs(current - lastWritten) < 0.001f)
                    {
                        controller.WalkingSpeed = stableBase;
                        if (Math.Abs(controller.WalkingSpeed - stableBase) >= 0.001f)
                            throw new InvalidOperationException("WalkingSpeed restore verification failed");
                    }

                    RemoveWalkingSpeedOwnership(id);
                }
                catch (Exception error)
                {
                    success = false;
                    Log.LogWarning($"[managed-restore] WalkingSpeed id={id}: {error.Message}");
                }
            }
            return success;
        }

        private static void RemoveWalkingSpeedOwnership(int id)
        {
            _walkingSpeedControllers.Remove(id);
            _lastWrittenWalkingSpeed.Remove(id);
            _baseWalkingSpeed.Remove(id);
        }

        private static bool RestoreOwnedAutoSpeedPairs()
        {
            bool success = true;
            var ids = new List<int>(AutoSpeedPlayers.Keys);
            foreach (int id in ids)
            {
                try
                {
                    LocalPlayer player = AutoSpeedPlayers[id];
                    if (player == null)
                    {
                        AutoSpeedPairs.CommitRestore(id);
                        AutoSpeedPlayers.Remove(id);
                        continue;
                    }

                    NumericMember speedMember = _autoTractorSpeedMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeed");
                    NumericMember speedLerpMember = _autoTractorSpeedLerpMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorSpeedLerp");
                    if (!speedMember.Resolved || !speedLerpMember.Resolved)
                        throw new InvalidOperationException("auto speed fields not found");

                    var live = new FloatPair(speedMember.GetFloat(player), speedLerpMember.GetFloat(player));
                    if (!AutoSpeedPairs.TryPlanRestore(id, live, out FloatPair restore))
                    {
                        AutoSpeedPlayers.Remove(id);
                        continue;
                    }

                    FloatPairTransactionResult result = FloatPairTransaction.TryWrite(
                        live,
                        restore,
                        value => speedMember.SetFloat(player, value),
                        value => speedLerpMember.SetFloat(player, value));
                    if (!result.Success)
                    {
                        if (!result.RollbackSucceeded)
                            AutoSpeedPairs.MarkUncertain(id);
                        throw new InvalidOperationException(result.Message);
                    }

                    AutoSpeedPairs.CommitRestore(id);
                    AutoSpeedPlayers.Remove(id);
                }
                catch (Exception error)
                {
                    success = false;
                    Log.LogWarning($"[managed-restore] Auto speed pair id={id}: {error.Message}");
                }
            }
            return success;
        }

        private static bool TryOwnLimitTractorSpeedDisabled(LocalPlayer player)
        {
            try
            {
                int id = player.GetInstanceID();
                bool current = player.limitTractorSpeed;
                if (OwnedLimitTractorSpeed.ContainsKey(id))
                {
                    if (!current)
                        return true;
                    OwnedLimitTractorSpeed.Remove(id);
                }

                if (!current)
                    return true;

                OwnedLimitTractorSpeed[id] = new OwnedLimitTractorSpeedState(player);
                player.limitTractorSpeed = false;
                if (player.limitTractorSpeed)
                    throw new InvalidOperationException("limitTractorSpeed write verification failed");
                return true;
            }
            catch (Exception error)
            {
                Log.LogWarning("[auto] Could not own limitTractorSpeed=false: " + error.Message);
                return false;
            }
        }

        private static bool RestoreOwnedLimitTractorSpeedValues()
        {
            bool success = true;
            var ids = new List<int>(OwnedLimitTractorSpeed.Keys);
            foreach (int id in ids)
            {
                try
                {
                    LocalPlayer player = OwnedLimitTractorSpeed[id].Player;
                    if (player == null)
                    {
                        OwnedLimitTractorSpeed.Remove(id);
                        continue;
                    }

                    if (!player.limitTractorSpeed)
                    {
                        player.limitTractorSpeed = true;
                        if (!player.limitTractorSpeed)
                            throw new InvalidOperationException("limitTractorSpeed restore verification failed");
                    }
                    OwnedLimitTractorSpeed.Remove(id);
                }
                catch (Exception error)
                {
                    success = false;
                    Log.LogWarning($"[managed-restore] limitTractorSpeed id={id}: {error.Message}");
                }
            }
            return success;
        }

        private static bool RestoreOwnedAutoStopValues()
        {
            bool success = true;
            var ids = new List<int>(OwnedAutoStops.Keys);
            foreach (int id in ids)
            {
                try
                {
                    OwnedAutoStopState state = OwnedAutoStops[id];
                    if (state.Player == null)
                    {
                        OwnedAutoStops.Remove(id);
                        continue;
                    }

                    NumericMember member = _autoTractorStartTimeMember ??= NumericMember.Resolve(typeof(LocalPlayer), "autoTractorStartTime");
                    if (!member.Resolved)
                        throw new InvalidOperationException("autoTractorStartTime field not found");

                    double current = member.GetDouble(state.Player);
                    if (Math.Abs(current - state.LastWritten) < 0.0001)
                    {
                        member.SetDouble(state.Player, state.Original);
                        if (Math.Abs(member.GetDouble(state.Player) - state.Original) >= 0.0001)
                            throw new InvalidOperationException("autoTractorStartTime restore verification failed");
                    }
                    OwnedAutoStops.Remove(id);
                }
                catch (Exception error)
                {
                    success = false;
                    Log.LogWarning($"[managed-restore] autoTractorStartTime id={id}: {error.Message}");
                }
            }
            return success;
        }

        private sealed class OwnedLimitTractorSpeedState
        {
            internal OwnedLimitTractorSpeedState(LocalPlayer player)
            {
                Player = player;
            }

            internal LocalPlayer Player { get; }
        }

        private readonly struct OwnedAutoStopState
        {
            internal OwnedAutoStopState(LocalPlayer player, double original, double lastWritten)
            {
                Player = player;
                Original = original;
                LastWritten = lastWritten;
            }

            internal LocalPlayer Player { get; }
            internal double Original { get; }
            internal double LastWritten { get; }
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

    }

    public class HotkeyBehaviour : MonoBehaviour
    {
        public HotkeyBehaviour(System.IntPtr ptr) : base(ptr) { }

        private bool _componentActive;
        private float _popupUntil;
        private string _popupText = "";
        // Set once if IMGUI throws (e.g. "Method unstripping failed" after a game update) so we stop
        // re-throwing every frame the popup is visible. Mirrors AutoSellMod's OnGUI fail-safe.
        private static bool _guiUnsupported;

        private void Awake()
        {
            _componentActive = false;
            try
            {
                if (Plugin.TryRegisterCreatingHotkeyBehaviour(this))
                    return;
            }
            catch (Exception error)
            {
                try
                {
                    Plugin.Log.LogError($"Could not register the hotkey component during Awake: {error}");
                }
                catch
                {
                    // Awake must remain fail-closed even if logging is unavailable.
                }
            }

            try
            {
                UnityEngine.Object.Destroy(this);
            }
            catch
            {
                // An unexpected component remains inert if Unity cannot destroy it.
            }
        }

        [HideFromIl2Cpp]
        internal void Activate()
        {
            _componentActive = true;
        }

        [HideFromIl2Cpp]
        internal void Deactivate()
        {
            _componentActive = false;
        }

        private void OnDestroy()
        {
            _componentActive = false;
        }

        private void Update()
        {
            try
            {
                if (!_componentActive || !Plugin.RuntimeActive) return;
                if (Input.GetKeyDown(Plugin.ToggleKey.Value))
                {
                    bool now = !Plugin.Enabled.Value;
                    Plugin.Enabled.Value = now;
                    Popup(now
                        ? $"Speed Boost: ON  (walk x{Plugin.WalkSpeedMultiplier.Value}, manual x{Plugin.ManualTractorMultiplier.Value}, auto x{Plugin.AutoTractorMultiplier.Value})"
                        : "Speed Boost: OFF");
                }
                if (Input.GetKeyDown(Plugin.SpeedUpKey.Value)) AdjustMultiplier(+Plugin.MultiplierStep.Value);
                if (Input.GetKeyDown(Plugin.SpeedDownKey.Value)) AdjustMultiplier(-Plugin.MultiplierStep.Value);
            }
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(Update), error);
            }
        }

        // Adjusts the multiplier for whatever mode you're currently in (walk / manual tractor / auto tractor).
        private void AdjustMultiplier(float delta)
        {
            Plugin.SpeedMode mode = Plugin.CurrentMode();
            ConfigEntry<float> entry = Plugin.MultiplierEntryFor(mode);
            float v = Plugin.ClampMultiplier(entry.Value + delta);
            entry.Value = v;

            string modeLabel = mode == Plugin.SpeedMode.AutoTractor ? "Auto Tractor"
                             : mode == Plugin.SpeedMode.ManualTractor ? "Manual Tractor"
                             : "Walk";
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
            try
            {
                if (!_componentActive || !Plugin.RuntimeActive) return;
                if (!Plugin.ShowTogglePopup.Value) return;
                if (Time.realtimeSinceStartup > _popupUntil) return;
                if (_guiUnsupported) return;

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
                Plugin.SafeLogCallbackFailure(nameof(OnGUI), e);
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
            try
            {
                if (!Plugin.RuntimeActive) return;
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
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(TractorWorkSpeed_Patch), error);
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
            try
            {
                if (!Plugin.RuntimeActive) return;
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
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(TractorWorkInterval_Patch), error);
            }
        }
    }

    internal static class WorkThrottle_Patch
    {
        static float _lastLog = -999f;

        internal static void Postfix(ref bool __result)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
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
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(WorkThrottle_Patch), error);
            }
        }
    }

    // ---- MOVEMENT speed: scale local tractor velocity only -----------------------
    internal static class CharacterControllerSpeed_Patch
    {
        internal static void Postfix(LocalPlayer __instance)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
                Plugin.ApplyControllerMovementBoost(__instance, nameof(CharacterControllerSpeed_Patch));
            }
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(CharacterControllerSpeed_Patch), error);
            }
        }
    }

    internal static class ManualMovementVelocity_Patch
    {
        internal static void Postfix(MilkCharacterController __instance, ref Vector3 velocity)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
                Plugin.BoostManualVehicleMovementVelocity(__instance, ref velocity);
            }
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(ManualMovementVelocity_Patch), error);
            }
        }
    }

    internal static class AutoTractorMovement_Patch
    {
        internal static void Prefix(LocalPlayer __instance)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
                Plugin.ApplyAutoTractorMovementBoost(__instance, nameof(Prefix));
            }
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(AutoTractorMovement_Patch) + ".Prefix", error);
            }
        }

        internal static void Postfix(LocalPlayer __instance)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
                Plugin.ApplyAutoTractorMovementBoost(__instance, nameof(Postfix));
                Plugin.ApplyAutoTractorOverrideVelocity(__instance);
            }
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(AutoTractorMovement_Patch) + ".Postfix", error);
            }
        }
    }

    internal static class AutoTractorDiagnostics_Patch
    {
        internal static void Postfix(LocalPlayer __instance)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
                Plugin.LogAutoTractorDiagnostics(__instance);
                Plugin.LogManualTractorDiagnostics(__instance);
            }
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(AutoTractorDiagnostics_Patch), error);
            }
        }
    }

    // Always-on: caches the local player's current state (walk / manual tractor / auto tractor)
    // so the static TractorWorkSpeed/Interval patches and the hotkeys know which multiplier to use.
    internal static class LocalPlayerStateCache_Patch
    {
        internal static void Postfix(LocalPlayer __instance)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
                Plugin.CacheLocalPlayerState(__instance);
            }
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(LocalPlayerStateCache_Patch), error);
            }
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
            try
            {
                if (!Plugin.RuntimeActive) return;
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
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(MoveVelocity_Patch), error);
            }
        }
    }

    internal static class MoveMovementFallback_Patch
    {
        static int _calls;
        static float _lastLog = -999f;

        internal static void Postfix(MilkCharacterController __instance, ref Vector3 velocity)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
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
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(MoveMovementFallback_Patch), error);
            }
        }
    }

    internal static class AutoTractorStart_Patch
    {
        internal static void Postfix(LocalPlayer __instance)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
                Plugin.TryShortenAutoTractorStop(__instance, nameof(AutoTractorStart_Patch));
            }
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(AutoTractorStart_Patch), error);
            }
        }
    }

    internal static class AutoTractorDidPerformWork_Patch
    {
        internal static void Postfix(LocalPlayer __instance, bool __result, WorkFlags usingVehicle)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
                if (!__result) return;
                if ((usingVehicle & WorkFlags.IsAutoTractor) != WorkFlags.IsAutoTractor &&
                    __instance.State != Player.PlayerState.AutoTractor)
                {
                    return;
                }

                Plugin.TryShortenAutoTractorStop(__instance, nameof(AutoTractorDidPerformWork_Patch));
            }
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(AutoTractorDidPerformWork_Patch), error);
            }
        }
    }

    internal static class AutoTractorRedo_Patch
    {
        internal static void Postfix(LocalPlayer __instance)
        {
            try
            {
                if (!Plugin.RuntimeActive) return;
                Plugin.TryShortenAutoTractorStop(__instance, nameof(AutoTractorRedo_Patch));
            }
            catch (Exception error)
            {
                Plugin.SafeLogCallbackFailure(nameof(AutoTractorRedo_Patch), error);
            }
        }
    }
}
