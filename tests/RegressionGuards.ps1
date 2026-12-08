#requires -Version 5.1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot

function Read-Text([string]$relativePath) {
    Get-Content -Raw -LiteralPath (Join-Path $repoRoot $relativePath)
}

function Assert-Contains([string]$text, [string]$pattern, [string]$message) {
    if ($text -notmatch $pattern) {
        throw $message
    }
}

function Assert-NotContains([string]$text, [string]$pattern, [string]$message) {
    if ($text -match $pattern) {
        throw $message
    }
}

function Assert-Before([string]$text, [string]$earlier, [string]$later, [string]$message) {
    $earlierIndex = $text.IndexOf($earlier)
    $laterIndex = $text.IndexOf($later)
    if ($earlierIndex -lt 0 -or $laterIndex -lt 0 -or $earlierIndex -ge $laterIndex) {
        throw $message
    }
}

function Get-RequiredMatch([string]$text, [string]$pattern, [string]$message) {
    $match = [regex]::Match($text, $pattern)
    if (-not $match.Success) {
        throw $message
    }
    return $match
}

$qol = Read-Text 'src/FarmTogether2.QoLMod/Plugin.cs'
$logic = Read-Text 'src/FarmTogether2.QoLMod/RuntimeLogic.cs'
$project = Read-Text 'src/FarmTogether2.QoLMod/FarmTogether2.QoLMod.csproj'
$testProject = Read-Text 'tests/FarmTogether2.QoLMod.Tests/FarmTogether2.QoLMod.Tests.csproj'
$managedTests = Read-Text 'tests/FarmTogether2.QoLMod.Tests/RuntimeLogicTests.cs'
$manifest = Read-Text 'mod.json' | ConvertFrom-Json
$expectedManifestFields = @(
    'schemaVersion',
    'id',
    'displayName',
    'assemblyName',
    'version',
    'project',
    'testProjects',
    'guardScripts',
    'installReadme',
    'supportedSteamBuild'
)
$actualManifestFields = @($manifest.PSObject.Properties.Name)
if (Compare-Object ($expectedManifestFields | Sort-Object) ($actualManifestFields | Sort-Object)) {
    throw 'mod.json must remain the closed ten-field QoL manifest.'
}

Assert-Contains $qol 'float\.IsNaN\(value\)' 'QoL Clamp must reject NaN before raw float patching.'
Assert-Contains $qol 'float\.IsNaN\(v\)' 'QoL ClampMultiplier must reject NaN.'
Assert-Contains $qol 'MaxMultiplier\s*=\s*20\.0f' 'QoL multiplier ceiling must allow the requested 20x range.'
Assert-Contains $qol 'MaxMovementSpeedCap_Max\s*=\s*20\.0f' 'QoL configurable movement ceiling must allow values up to 20.'
Assert-Contains $qol 'AutoInternalSpeedCap_Max\s*=\s*16\.0f' 'QoL auto internal ceiling must allow values up to 16.'
Assert-Contains $qol '_autoInternalClampPatchActive' 'QoL auto field fallback must depend on actual raw patch success.'
Assert-Contains $qol 'module\.ModuleMemorySize' 'QoL must capture GameAssembly.dll size before using an RVA.'
Assert-Contains $qol 'RuntimeFeaturePolicy\.ShouldApplyManualPhysicalBoost' 'QoL manual physical helper must use the tested runtime policy.'
Assert-Contains $qol 'LocalModeLatch\.Mode' 'QoL manual physical helper must respect the auto-tractor latch.'
Assert-Contains $qol 'StableFloatPairTracker<int>' 'QoL auto field fallback must use the tested pair tracker.'
Assert-Contains $qol 'FloatPairTransaction\.TryWrite' 'QoL auto field writes must use the rollback-reporting pair transaction.'
Assert-Contains $qol 'AutoSpeedPairs\.IsUncertain' 'QoL auto field writes must block reuse of an uncertain identity.'
Assert-Contains $qol 'AutoSpeedPairs\.MarkUncertain' 'QoL auto field writes must retain rollback-failure uncertainty.'
Assert-NotContains $qol 'AccessTools\.Property\(typeof\(LocalPlayer\), "autoTractor(Speed|SpeedLerp|StartTime)"' 'QoL auto tractor private fields must not be resolved as properties only.'
Assert-Contains $qol 'AccessTools\.Field\(type, name\)' 'QoL auto tractor private member resolver must check fields.'
Assert-Contains $qol 'SharedWorkThrottleBypass\.SetOwner' 'QoL must use shared SkipWorkThrottle ownership.'
Assert-NotContains $qol 'Player\.SkipWorkThrottle = want;' 'QoL must not directly overwrite shared SkipWorkThrottle with its local want.'
Assert-Contains $qol 'SharedOwnerCoordinator' 'QoL shared throttle ownership must use the tested managed coordinator.'
Assert-Contains $logic 'SharedOwnerTransaction\.TrySetOwner' 'QoL shared throttle coordinator must use the tested managed transaction.'
Assert-Contains $logic 'void RecordReconcileResult\(bool succeeded\)' 'QoL lifecycle must record whether runtime reconciliation succeeded.'
Assert-Contains $logic 'if \(!_runtimeReconciled\)\s*throw new InvalidOperationException' 'QoL lifecycle must prevent activation before reconciliation succeeds.'
Assert-Contains $logic 'class PerSourceLogThrottle' 'QoL high-frequency debug logging must use a managed per-source throttle.'
Assert-Contains $qol 'AutoInternalSpeedCap_Default\s*=\s*3\.75f' 'QoL auto speed cap original value must match Steam build 26706497.'
Assert-Contains $qol 'GameAssembly_AutoWorkIntervalFloor_Rva\s*=\s*0x1B3D694' 'QoL auto work interval floor RVA must match Steam build 26706497.'
Assert-Contains $qol 'GameAssembly_AutoSpeedCap_Rva\s*=\s*0x1B3D698' 'QoL auto speed cap RVA must match Steam build 26706497.'
Assert-Contains $qol 'GameAssembly_MaxAbsoluteSpeed_Rva\s*=\s*0x1B3CDBC' 'QoL maximum player speed RVA must match Steam build 26706497.'
Assert-Contains $qol 'float cap = Math\.Max\(0f, ManualPhysicalSpeedCap\.Value\);\s*if \(RespectAntiCheatCap\.Value\)\s*desired = Math\.Min\(desired, MovementSpeed_AntiCheatMax\);\s*else if \(cap > 0f\)\s*desired = Math\.Min\(desired, cap\);' 'QoL manual physical speed cap must treat zero as no additional cap.'
Assert-Contains $qol 'set 0 for no additional physical speed cap\. Disable EnableManualPhysicalMovementBoost to use only WalkingSpeed scaling\.' 'QoL ManualPhysicalSpeedCap description must match its implementation.'
Assert-NotContains $qol 'Set 0 to only use WalkingSpeed scaling\.' 'QoL must not describe a zero ManualPhysicalSpeedCap as disabling physical velocity scaling.'

# Native patches stay fingerprint-gated to the currently supported Steam build.
Assert-Contains $qol 'ExpectedGameAssemblySha256\s*=\s*"59e12cfc960591d0636584f77d2d3befa14f26a394628a16f8b117f186fa2df5"' 'QoL GameAssembly.dll hash must match the trusted Steam build 26706497 evidence.'
Assert-Contains $qol 'ExpectedGlobalMetadataSha256\s*=\s*"74c9138f2a21928f0ebb20eb61fc3ea9bb7b7e5a70867af0e58cbd970294788c"' 'QoL global-metadata.dat hash must match the trusted Steam build 26706497 evidence.'
Assert-Contains $qol 'RuntimeCompatibilityVerifier\.Verify' 'QoL must verify both trusted runtime hashes.'
$loadMatch = Get-RequiredMatch $qol '(?s)public override void Load\(\)\s*\{(?<body>.*?)\n\s*public override bool Unload' 'Could not isolate the QoL Load method.'
$loadBody = $loadMatch.Groups['body'].Value
Assert-Contains $loadBody 'if \(!RuntimeLease\.TryAcquire\(this\)\)' 'QoL must reject duplicate process-wide plugin owners before initialization.'
Assert-Before $loadBody 'RuntimeLease.TryAcquire(this)' '_ownsRuntimeLease = true;' 'QoL must acquire the process-wide owner lease before recording local ownership.'
Assert-Before $loadBody 'RuntimeLease.TryAcquire(this)' 'Log = base.Log;' 'QoL must acquire the process-wide owner lease before replacing static logging state.'
Assert-Before $loadBody 'RuntimeLease.TryAcquire(this)' 'RuntimeLifecycle.BeginLoad();' 'QoL must acquire the process-wide owner lease before mutating lifecycle state.'
Assert-Before $loadBody 'RuntimeLease.TryAcquire(this)' 'Config.Bind' 'QoL must acquire the process-wide owner lease before binding static configuration state.'
Assert-Before $loadBody 'RuntimeLifecycle.BeginLoad();' 'PrepareRuntimeCapabilities()' 'QoL must close the runtime callback gate before preparing runtime capabilities.'
Assert-Before $loadBody 'PrepareRuntimeCapabilities()' 'InstallHarmonyPatchesTransactional()' 'QoL must decide native capability availability before Harmony mutation.'
Assert-Before $loadBody 'InstallHarmonyPatchesTransactional()' 'ReconcileRuntimeState("initial load")' 'QoL native reconciliation must happen only after the required Harmony transaction succeeds.'
Assert-Contains $loadBody 'if \(!ReconcileRuntimeState\("initial load"\)\)' 'QoL initial load must fail closed when runtime reconciliation fails.'
Assert-Before $loadBody 'ReconcileRuntimeState("initial load")' 'RuntimeLease.TryBeginComponentCreation(this)' 'QoL must reconcile shared state successfully before creating or activating the hotkey component.'
Assert-NotContains $loadBody 'compatibility rollback' 'QoL fingerprint mismatch must not disable managed features.'
Assert-Contains $qol 'Native RVA patches are unavailable' 'QoL must explicitly mark native patches unavailable on an unverified build.'
Assert-Contains $qol 'Managed features will continue' 'QoL must continue managed features when native fingerprints do not match.'
Assert-Contains $loadBody 'TryDeactivateAndCleanup\("Harmony installation rollback"\)' 'QoL Harmony installation failure must fully clean and release its owner lease.'
Assert-Before $loadBody 'RuntimeLease.TryBeginComponentCreation(this)' 'AddComponent<HotkeyBehaviour>()' 'QoL must open the exact Awake registration window before AddComponent.'
Assert-Before $loadBody 'AddComponent<HotkeyBehaviour>()' 'RuntimeLease.EndComponentCreation(this)' 'QoL must close the Awake registration window after AddComponent returns or throws.'
Assert-Before $loadBody 'RuntimeLease.EndComponentCreation(this)' 'RuntimeLease.TryConfirmComponent' 'QoL must close creation before checking the AddComponent return wrapper.'
Assert-Contains $loadBody 'registered\.Pointer != IntPtr\.Zero\s*&&\s*registered\.Pointer == returned\.Pointer' 'QoL must verify that the AddComponent return wrapper represents the exact Awake-registered native component.'
Assert-Before $loadBody 'AddComponent<HotkeyBehaviour>()' 'RuntimeLifecycle.Activate();' 'QoL callbacks must remain gated until activation is complete.'
Assert-Contains $loadBody 'TryDeactivateAndCleanup\("activation rollback"\)' 'QoL must clean every partial activation failure.'

# All required Harmony targets and callbacks are resolved first, installed atomically, and verified by owner.
$installMatch = Get-RequiredMatch $qol '(?s)private bool InstallHarmonyPatchesTransactional\(\)\s*\{(?<body>.*?)\n\s*private static bool TryResolveHarmonyPatches' 'Could not isolate the transactional Harmony installer.'
$installBody = $installMatch.Groups['body'].Value
Assert-Before $installBody 'TryResolveHarmonyPatches' 'RemoveOwnedHarmonyPatchesAndVerify("pre-clean")' 'QoL must resolve every required target and callback before pre-cleaning the Harmony owner.'
Assert-Contains $installBody '_harmony\.Patch\(' 'QoL transactional Harmony installer must apply the resolved callbacks.'
Assert-Contains $installBody 'HasExpectedOwnedPatch' 'QoL transactional Harmony installer must verify exact callback methods.'
Assert-Contains $installBody 'CountOwnedHarmonyCallbacks' 'QoL transactional Harmony installer must verify the exact owner callback count.'
Assert-Contains $installBody 'RemoveOwnedHarmonyPatchesAndVerify\("failed-install cleanup"\)' 'QoL must clean and verify the Harmony owner after a failed transaction.'
$resolveMatch = Get-RequiredMatch $qol '(?s)private static bool TryResolveHarmonyPatches.*?\{(?<body>.*?)\n\s*private bool RemoveOwnedHarmonyPatchesAndVerify' 'Could not isolate required Harmony patch resolution.'
$resolveBody = $resolveMatch.Groups['body'].Value
if ([regex]::Matches($resolveBody, 'new HarmonyPatchSpec\(').Count -ne 11) {
    throw 'QoL must keep ten always-on and one manual opt-in Harmony patch specifications in the transaction.'
}
Assert-Contains $resolveBody 'typeof\(LocalPlayer\), "Update", typeof\(LocalPlayerStateCache_Patch\)' 'QoL local-player state cache hook must be required, not optional.'
Assert-Contains $resolveBody 'typeof\(GameGlobals\.Game\), "TractorWorkSpeed", typeof\(TractorWorkSpeed_Patch\)' 'QoL work-speed hook must be required.'
Assert-Contains $resolveBody 'typeof\(GameGlobals\.Game\), "TractorWorkInterval", typeof\(TractorWorkInterval_Patch\)' 'QoL work-interval hook must be required.'
Assert-Contains $resolveBody 'typeof\(Player\), "CheckWorkThrottle", typeof\(WorkThrottle_Patch\)' 'QoL throttle hook must be required.'
Assert-Contains $resolveBody 'typeof\(LocalPlayer\), "Update", typeof\(AutoTractorMovement_Patch\)' 'QoL auto-field fallback hook must be required.'
Assert-Contains $resolveBody 'typeof\(LocalPlayer\), "StartAutoTractor", typeof\(AutoTractorStart_Patch\)' 'QoL auto-stop start hook must be required.'
Assert-Contains $resolveBody 'typeof\(LocalPlayer\), "DidPerformWork", typeof\(AutoTractorDidPerformWork_Patch\)' 'QoL auto-stop work hook must be required.'
Assert-Contains $resolveBody 'typeof\(LocalPlayer\), "ReDoAutoTractor", typeof\(AutoTractorRedo_Patch\)' 'QoL auto-stop retry hook must be required.'
$alwaysOnSpecs = Get-RequiredMatch $resolveBody '(?s)var specs = new List<HarmonyPatchSpec>\s*\{(?<body>.*?)\n\s*\};' 'Could not isolate QoL always-on Harmony specifications.'
if ([regex]::Matches($alwaysOnSpecs.Groups['body'].Value, 'new HarmonyPatchSpec\(').Count -ne 10) {
    throw 'QoL must keep exactly ten always-on Harmony patch specifications.'
}
Assert-NotContains $alwaysOnSpecs.Groups['body'].Value 'ManualMovementVelocity_Patch|AutoKccVelocity_Patch' 'Disabled low-level ref-velocity hooks must not be registered in the always-on Harmony transaction.'
Assert-Contains $resolveBody '(?s)if \(EnableManualPhysicalMovementBoost\.Value\)\s*\{\s*specs\.Add\(new HarmonyPatchSpec\(typeof\(MilkCharacterController\), "updateMovement", typeof\(ManualMovementVelocity_Patch\)' 'QoL manual ref-velocity hook must only be registered when its startup opt-in is enabled.'
Assert-NotContains $resolveBody 'AutoOverrideVelocity_Patch|set_OverrideVelocity|AutoKccVelocity_Patch|KinematicCharacterController_ICharacterController_UpdateVelocity' 'QoL auto movement must not register ref-velocity or unused setter hooks.'
Assert-Contains $qol '(?s)internal static void Postfix\(LocalPlayer __instance\).*?ApplyAutoTractorMovementBoost\(__instance, nameof\(Postfix\)\);\s*Plugin\.ApplyAutoTractorOverrideVelocity\(__instance\);' 'QoL LocalPlayer.Update postfix must actively write the auto controller OverrideVelocity after game logic runs.'
Assert-Contains $qol 'desired\s*=\s*_autoInternalClampPatchActive\s*\?\s*fieldSpeed \* multiplier\s*:\s*fieldSpeed;' 'QoL auto OverrideVelocity path must still apply the requested multiplier when the native auto clamp is active.'
Assert-NotContains $qol 'controller\.OverrideVelocity\s*=' 'QoL must compile against the Hosted read-only OverrideVelocity contract.'
Assert-Contains $qol 'AccessTools\.PropertySetter\(\s*typeof\(MilkCharacterController\),\s*nameof\(MilkCharacterController\.OverrideVelocity\)\)' 'QoL must resolve the real runtime OverrideVelocity setter without requiring it in the Hosted API contract.'
Assert-Contains $qol '_overrideVelocitySetter\.Invoke\(controller, new object\[\] \{ velocity \}\)' 'QoL must apply auto velocity through the resolved runtime setter.'
Assert-Contains $qol '_harmony\.UnpatchSelf\(\)' 'QoL Harmony cleanup must remove all callbacks owned by the plugin GUID.'
Assert-Contains $qol 'Harmony\.GetAllPatchedMethods\(\)' 'QoL Harmony cleanup must verify owner residue globally.'
Assert-Contains $qol 'patch\.PatchMethod == expected' 'QoL Harmony verification must compare the exact callback MethodInfo.'
Assert-Contains $qol 'patch\.owner, MyPluginInfo\.PLUGIN_GUID' 'QoL Harmony verification must check callback ownership.'

$allCallbacks = [regex]::Matches($qol, '(?m)^\s*internal static void (?:Prefix|Postfix)\([^\r\n]*\)\s*$')
$gatedCallbacks = [regex]::Matches($qol, '(?m)^\s*internal static void (?:Prefix|Postfix)\([^\r\n]*\)\s*\r?\n\s*\{\s*\r?\n\s*try\s*\r?\n\s*\{\s*\r?\n\s*if \(!Plugin\.RuntimeActive\) return;')
if ($allCallbacks.Count -eq 0 -or $gatedCallbacks.Count -ne $allCallbacks.Count) {
    throw "Every static Harmony callback must read the runtime gate inside its try/catch boundary ($($gatedCallbacks.Count)/$($allCallbacks.Count) gated)."
}
$guardedCallbacks = [regex]::Matches($qol, '(?m)^\s*internal static void (?:Prefix|Postfix)\([^\r\n]*\)\s*\r?\n\s*\{\s*\r?\n\s*try\s*\r?\n\s*\{\s*\r?\n\s*if \(!Plugin\.RuntimeActive\) return;')
if ($guardedCallbacks.Count -ne $allCallbacks.Count) {
    throw "Every static Harmony callback must enter a try/catch boundary before reading runtime, game, or configuration state ($($guardedCallbacks.Count)/$($allCallbacks.Count) guarded)."
}
Assert-Contains $qol 'internal static void SafeLogCallbackFailure\(string source, Exception error\)' 'QoL callback catches must use a logging path that cannot rethrow.'
Assert-Contains $qol 'private void Update\(\)\s*\{\s*try\s*\{\s*if \(!_componentActive \|\| !Plugin\.RuntimeActive\) return;' 'QoL hotkey Update callback must read both activation gates inside its callback boundary.'
Assert-Contains $qol 'private void OnGUI\(\)\s*\{\s*try\s*\{\s*if \(!_componentActive \|\| !Plugin\.RuntimeActive\) return;' 'QoL OnGUI callback must read both activation gates inside its callback boundary.'
Assert-Contains $qol 'private void Update\(\)\s*\{\s*try\s*\{\s*if \(!_componentActive \|\| !Plugin\.RuntimeActive\) return;(?s).*?Input\.GetKeyDown' 'QoL hotkey Update must catch gate, input, configuration, time, popup, and logging failures.'
Assert-Contains $qol 'private void OnGUI\(\)\s*\{\s*try\s*\{\s*if \(!_componentActive \|\| !Plugin\.RuntimeActive\) return;\s*if \(!Plugin\.ShowTogglePopup\.Value\)' 'QoL OnGUI must read activation gates, configuration, and Unity time inside its callback boundary.'
Assert-Contains $qol 'internal static void ApplyAutoTractorMovementBoost\(LocalPlayer player, string source\)\s*\{\s*try\s*\{\s*if \(player == null \|\| player\.IsRemote\) return;' 'QoL auto-tractor movement must read IsRemote inside its callback boundary.'
Assert-Contains $qol 'internal static void LogAutoTractorDiagnostics\(LocalPlayer player\)\s*\{\s*try' 'QoL auto diagnostics must put all player and time reads inside its callback boundary.'
Assert-Contains $qol 'internal static void LogManualTractorDiagnostics\(LocalPlayer player\)\s*\{\s*try' 'QoL manual diagnostics must put all player and time reads inside its callback boundary.'
Assert-Contains $qol 'AutoTractorDidPerformWork_Patch(?s).*?try\s*\{\s*if \(!Plugin\.RuntimeActive\) return;(?s).*?__instance\.State' 'QoL DidPerformWork callback must read its runtime gate and player state inside its callback boundary.'
$awakeMatch = Get-RequiredMatch $qol '(?s)private void Awake\(\)\s*\{(?<body>.*?)\n\s*\[HideFromIl2Cpp\]' 'Could not isolate the QoL hotkey Awake callback.'
$awakeBody = $awakeMatch.Groups['body'].Value
Assert-Before $awakeBody 'Plugin.TryRegisterCreatingHotkeyBehaviour(this)' 'UnityEngine.Object.Destroy(this)' 'QoL Awake must register the exact new component or destroy the unexpected instance.'
Assert-Contains $awakeBody 'catch \(Exception error\)' 'QoL Awake registration failures must not escape across the IL2CPP callback boundary.'
Assert-Contains $qol '\[HideFromIl2Cpp\]\s*internal void Activate\(\)' 'QoL managed component activation must stay hidden from IL2CPP.'
Assert-Contains $qol '\[HideFromIl2Cpp\]\s*internal void Deactivate\(\)' 'QoL managed component deactivation must stay hidden from IL2CPP.'

# Every live runtime setting has a mirrored subscription, and no startup-only setting is advertised as live.
$expectedRuntimeSettings = @(
    'Enabled',
    'RespectAntiCheatCap',
    'BypassWorkThrottle',
    'EnableMovementBoost',
    'EnableManualPhysicalMovementBoost',
    'ManualPhysicalSpeedCap',
    'EnableAutoMovementBoost',
    'EnableAutoPhysicalMovementBoost',
    'AutoPhysicalSpeedCap',
    'EnableAutoInternalClampPatch',
    'AutoInternalSpeedCap',
    'AutoInternalWorkIntervalFloor',
    'EnableAutoStopBoost',
    'MaxMovementSpeedCap'
)
$subscribeMatch = Get-RequiredMatch $qol '(?s)private static void SubscribeRuntimeSettingChanges\(\).*?\{(?<body>.*?)\n\s*\}' 'Could not isolate runtime setting subscriptions.'
$unsubscribeMatch = Get-RequiredMatch $qol '(?s)private static void UnsubscribeRuntimeSettingChanges\(\).*?\{(?<body>.*?)\n\s*\}' 'Could not isolate runtime setting unsubscriptions.'
$subscribed = @()
foreach ($match in [regex]::Matches($subscribeMatch.Groups['body'].Value, '(?m)^\s*(?<name>\w+)\.SettingChanged \+= OnRuntimeSettingChanged;')) {
    $subscribed += $match.Groups['name'].Value
}
$unsubscribed = @()
foreach ($match in [regex]::Matches($unsubscribeMatch.Groups['body'].Value, '(?m)^\s*(?<name>\w+)\.SettingChanged -= OnRuntimeSettingChanged;')) {
    $unsubscribed += $match.Groups['name'].Value
}
if (Compare-Object ($expectedRuntimeSettings | Sort-Object) ($subscribed | Sort-Object)) {
    throw 'QoL runtime setting subscriptions do not match the supported live configuration set.'
}
if (Compare-Object ($expectedRuntimeSettings | Sort-Object) ($unsubscribed | Sort-Object)) {
    throw 'QoL runtime setting unsubscriptions must exactly mirror subscriptions.'
}

# Unload is fail-closed and retryable until all owned state and Harmony residue are gone.
Assert-Contains $qol 'public override bool Unload\(\)' 'QoL unload must report cleanup success to BepInEx.'
$unloadMatch = Get-RequiredMatch $qol '(?s)public override bool Unload\(\)\s*\{(?<body>.*?)\n\s*internal static bool RuntimeActive' 'Could not isolate QoL Unload.'
$unloadBody = $unloadMatch.Groups['body'].Value
Assert-Contains $unloadBody 'if \(!_ownsRuntimeLease\)\s*return true;' 'QoL non-owner Unload must be a side-effect-free success.'
$cleanupMatch = Get-RequiredMatch $qol '(?s)private bool TryDeactivateAndCleanup\(string reason\)\s*\{(?<body>.*?)\n\s*private bool TryDeactivateAndCleanupOwnedState' 'Could not isolate the QoL owner-lease cleanup wrapper.'
$cleanupBody = $cleanupMatch.Groups['body'].Value
Assert-Contains $cleanupBody 'if \(!_ownsRuntimeLease\)\s*return true;' 'QoL cleanup must leave global state untouched for a non-owner.'
Assert-Contains $cleanupBody 'RuntimeLease\.TryCleanupAndRelease' 'QoL owner cleanup must release the lease only through the tested transaction.'
Assert-Contains $cleanupBody 'if \(released\)\s*\{\s*_hotkeyBehaviour = null;\s*_ownsRuntimeLease = false;' 'QoL must retain local ownership and the exact component until global cleanup succeeds.'
$ownedCleanupMatch = Get-RequiredMatch $qol '(?s)private bool TryDeactivateAndCleanupOwnedState\(\s*string reason,\s*HotkeyBehaviour\? ownedBehaviour\)\s*\{(?<body>.*?)\n\s*// Player\.SkipWorkThrottle' 'Could not isolate retryable QoL owned-state cleanup.'
$ownedCleanupBody = $ownedCleanupMatch.Groups['body'].Value
Assert-Contains $ownedCleanupBody '^\s*RuntimeLifecycle\.BeginCleanup\(\);' 'QoL cleanup must close both runtime gates first.'
Assert-Before $ownedCleanupBody 'RuntimeLifecycle.BeginCleanup();' 'ownedBehaviour.Deactivate();' 'QoL cleanup must close the global gate before disabling the exact hotkey component.'
Assert-Before $ownedCleanupBody 'ownedBehaviour.Deactivate();' 'UnsubscribeRuntimeSettingChanges();' 'QoL cleanup must disable the exact hotkey component before restoring shared runtime state.'
Assert-Contains $ownedCleanupBody 'UnsubscribeRuntimeSettingChanges\(\)' 'QoL cleanup must unsubscribe live setting callbacks.'
if ([regex]::Matches($ownedCleanupBody, '\.Reconcile\(false\)').Count -ne 2) {
    throw 'QoL cleanup must reconcile both native patch sets to the inactive state.'
}
Assert-Contains $ownedCleanupBody 'HasCleanupObligation' 'QoL unload must fail while native cleanup remains outstanding.'
Assert-Contains $ownedCleanupBody 'SharedWorkThrottleBypass\.SetOwner\(MyPluginInfo\.PLUGIN_GUID, false, Log\)' 'QoL cleanup must release its shared throttle owner.'
Assert-Contains $ownedCleanupBody 'SharedWorkThrottleBypass\.HasOwner\(MyPluginInfo\.PLUGIN_GUID\)' 'QoL cleanup must verify shared throttle ownership is absent.'
Assert-Contains $ownedCleanupBody 'RestoreOwnedWalkingSpeeds\(\)' 'QoL cleanup must restore every WalkingSpeed value it still owns.'
Assert-Contains $ownedCleanupBody 'RestoreOwnedAutoSpeedPairs\(\)' 'QoL cleanup must restore every auto-speed pair it still owns.'
Assert-Contains $ownedCleanupBody 'RestoreOwnedLimitTractorSpeedValues\(\)' 'QoL cleanup must restore every limitTractorSpeed value it still owns.'
Assert-Contains $ownedCleanupBody 'RestoreOwnedAutoStopValues\(\)' 'QoL cleanup must restore every autoTractorStartTime value it still owns.'
Assert-Contains $ownedCleanupBody 'RemoveOwnedHarmonyPatchesAndVerify\(reason\)' 'QoL cleanup must remove and verify every Harmony callback owned by the plugin.'
Assert-Contains $ownedCleanupBody 'RuntimeLifecycle\.CompleteCleanup\(LocalModeLatch\)' 'QoL successful cleanup must reset the mode latch through the tested lifecycle seam.'
Assert-Before $ownedCleanupBody 'RemoveOwnedHarmonyPatchesAndVerify(reason)' 'UnityEngine.Object.Destroy(ownedBehaviour)' 'QoL must destroy the exact hotkey component only after all shared cleanup obligations are gone.'
Assert-Contains $ownedCleanupBody '(?s)if \(success && ownedBehaviour != null\)\s*\{.*?UnityEngine\.Object\.Destroy\(ownedBehaviour\)' 'QoL must destroy only the exact registered component and only after prior cleanup succeeds.'
Assert-Contains $ownedCleanupBody 'return success;' 'QoL unload must remain retryable after incomplete cleanup.'

# Movement/native ownership must distinguish verified active state, uncertainty, and values owned by other code.
Assert-Contains $qol '_movementSpeedCapPatchActive' 'QoL must retain the movement native cap active state.'
Assert-Contains $qol '_movementSpeedCapPatchUncertain' 'QoL must retain movement native cap uncertainty.'
Assert-Contains $qol '_movementSpeedCapVerifiedActive' 'QoL must only use the raised WalkingSpeed cap after verified native activation.'
Assert-Contains $qol 'float normalizedConfiguredCap = Clamp\(\s*MaxMovementSpeedCap\.Value,\s*MovementSpeed_AntiCheatMax,\s*MaxMovementSpeedCap_Max\)' 'QoL must normalize MaxMovementSpeedCap at every WalkingSpeed use.'
Assert-Contains $qol '!RespectAntiCheatCap\.Value && _movementSpeedCapVerifiedActive\s*\? normalizedConfiguredCap\s*:\s*MovementSpeed_AntiCheatMax' 'QoL WalkingSpeed must use the raised cap only while its native patch is verified active.'
Assert-Contains $qol 'OwnedLimitTractorSpeed' 'QoL must track ownership of limitTractorSpeed changes.'
Assert-Contains $qol 'TryOwnLimitTractorSpeedDisabled' 'QoL must claim limitTractorSpeed only through the ownership helper.'
Assert-Contains $qol 'RestoreOwnedLimitTractorSpeedValues' 'QoL must restore owned limitTractorSpeed values on disable, configuration changes, and unload.'

Assert-Contains $qol 'public bool ProtectionUncertain => _uncertainProtections\.Count != 0' 'QoL native memory writer must retain protection uncertainty.'
Assert-Contains $qol 'TryRecoverProtection' 'QoL native memory writer must provide retryable protection recovery.'
Assert-Contains $qol '_uncertainProtections\[rva\] = oldProtect' 'QoL must retain the original protection after a restore failure.'
Assert-Contains $qol 'throw protectionFailure;' 'QoL must fail a native write when memory protection restoration fails.'
Assert-NotContains $qol 'LogWarning\([^\r\n]*restore memory protection' 'QoL must not downgrade memory-protection restoration failure to a warning.'

Assert-Contains $logic 'class NativeFloatPatchSet' 'QoL must keep native patch state in a managed testable component.'
Assert-Contains $logic 'IsRangeValid\(_targets\[index\]\.Rva, FloatByteCount\)' 'All native patch RVAs must pass a module-size check before reads.'
Assert-Contains $logic 'TryWriteTransaction' 'Native pair writes must use transactional rollback.'
Assert-Contains $logic 'HasCleanupObligation' 'Native patch ownership and uncertainty must remain visible to unload.'
Assert-Contains $logic '_memory\.ProtectionUncertain && !_memory\.TryRecoverProtection' 'Native reconciliation must retry protection restoration before any read or fallback decision.'
Assert-NotContains $logic '_memory\.ProtectionUncertain && !_memory\.TryRecoverProtection[^}]*_stateUncertain\s*=\s*true' 'Shared protection uncertainty must not poison a patch set that did not attempt a write.'
Assert-Contains $logic 'RememberExternalTargets' 'All unexpected native values must be preserved as external state.'
Assert-Contains $logic 'InspectForExternalValues' 'Managed fallback must inspect native targets even when the raw patch is disabled by configuration.'
Assert-Contains $logic 'Preserved external native values and blocked managed fallback' 'Externally owned native values must block managed fallback without becoming plugin-owned.'
Assert-Contains $logic 'class TractorModeLatch' 'QoL must keep the local tractor mode latch in managed testable code.'
Assert-Contains $logic 'class RuntimeLifecycleState' 'QoL load, activation, and cleanup gates must use a managed testable lifecycle seam.'
Assert-Contains $logic 'struct ManagedOwnershipReconcileResult' 'QoL managed ownership reconciliation must use a managed testable aggregate result.'
Assert-Contains $logic 'class RuntimeOwnerLease' 'QoL singleton ownership and exact-component cleanup must use a managed testable lease.'
Assert-Contains $logic 'if \(_component == null\)\s*\{\s*ownedComponent = null!;\s*return false;' 'QoL must require Awake registration before accepting an AddComponent return wrapper.'
Assert-Contains $logic 'if \(!cleanupSucceeded\)\s*return false;\s*_componentCreationInProgress = false;\s*_component = null;\s*_owner = null;' 'QoL must retain its owner and exact component until cleanup succeeds.'
Assert-Contains $logic 'class SharedOwnerTransaction' 'QoL shared throttle updates must use a managed testable transaction.'
Assert-Contains $qol 'internal static bool ApplyWorkThrottleBypass\(\)' 'QoL shared throttle reconciliation must report failure to its caller.'
Assert-Contains $qol 'private static bool ReconcileRuntimeState\(string reason\)' 'QoL runtime reconciliation must report whether activation is safe.'
$reconcileMatch = Get-RequiredMatch $qol '(?s)private static bool ReconcileRuntimeState\(string reason\)\s*\{(?<body>.*?)\n\s*private static class SharedWorkThrottleBypass' 'Could not isolate runtime reconciliation.'
$reconcileBody = $reconcileMatch.Groups['body'].Value
Assert-Contains $reconcileBody 'lock \(RuntimeStateLock\)\s*\{\s*if \(!RuntimeLifecycle\.RuntimeStateReady\)\s*return false;' 'QoL must recheck lifecycle readiness inside the runtime-state lock.'
Assert-Before $reconcileBody 'if (!RuntimeLifecycle.RuntimeStateReady)' 'ApplyWorkThrottleBypass()' 'QoL must reject an in-flight configuration callback before any shared or native mutation after cleanup starts.'
Assert-Contains $qol 'if \(!sharedThrottleSynchronized\)\s*\{\s*RuntimeLifecycle\.RecordReconcileResult\(false\);\s*return false;' 'QoL reconciliation must stop before later runtime mutation when shared throttle state is not synchronized.'
Assert-Contains $qol 'private static bool ReconcileManagedOwnership\(\)' 'QoL managed ownership reconciliation must report incomplete restoration.'
Assert-Contains $qol 'if \(!managedOwnershipSynchronized\)\s*\{\s*RuntimeLifecycle\.RecordReconcileResult\(false\);\s*return false;' 'QoL reconciliation must keep callbacks inactive when managed ownership restoration is incomplete.'
Assert-Before $qol 'bool managedOwnershipSynchronized = ReconcileManagedOwnership();' 'RuntimeLifecycle.RecordReconcileResult(true);' 'QoL must verify managed ownership before recording successful reconciliation.'
Assert-Contains $qol 'MovementDebugLogThrottle\.ShouldLog\(source, Time\.realtimeSinceStartup, 1f\)' 'QoL WalkingSpeed debug output must be throttled independently per callback source.'
Assert-Contains $logic 'class StableFloatPairTracker' 'QoL must keep partial-drift recovery in managed testable code.'
Assert-Contains $testProject '\.\.\\\.\.\\src\\FarmTogether2\.QoLMod\\RuntimeLogic\.cs' 'Managed tests must compile the production RuntimeLogic.cs seam.'
Assert-Contains $managedTests 'MatchingNativeHashesEnableCompatibility' 'Managed tests must cover trusted runtime hash acceptance.'
Assert-Contains $managedTests 'MissingOrMismatchedNativeHashFailsClosed' 'Managed tests must cover missing and mismatched runtime hashes.'
Assert-Contains $managedTests 'DisabledColdStartDoesNotTouchNativeMemory' 'Managed tests must cover disabled cold-start native behavior.'
Assert-Contains $managedTests 'PreexistingDesiredValuesArePreservedWithoutClaimingOwnership' 'Managed tests must preserve a cold desired value owned by other code.'
Assert-Contains $managedTests 'SecondAddressFailureRollsBackFirstAddress' 'Managed tests must cover native pair rollback.'
Assert-Contains $managedTests 'RestoreFailureRollsBackToTheFullyAppliedPair' 'Managed tests must cover transactional native restore failure.'
Assert-Contains $managedTests 'RestoreRollbackFailureCanBeCleanedUpOnRetry' 'Managed tests must prove native restore rollback failures remain retryable.'
Assert-Contains $managedTests 'PartialNativeDriftRestoresOwnedRemainderAndBlocksFallback' 'Managed tests must prevent fallback over a partial native patch.'
Assert-Contains $managedTests 'ReadFailureWhileAppliedKeepsManagedFallbackBlocked' 'Managed tests must block fallback when native ownership cannot be checked.'
Assert-Contains $managedTests 'ColdReadFailureKeepsManagedFallbackBlockedWithoutClaimingCleanup' 'Managed tests must block fallback on a cold native read failure without claiming a write occurred.'
Assert-Contains $managedTests 'RollbackFailureKeepsFallbackBlockedUntilAReconcileProvesThePair' 'Managed tests must block fallback after an incomplete native rollback.'
Assert-Contains $managedTests 'PartialPairDriftReusesOnlyTheStillOwnedStableBase' 'Managed tests must cover partial auto-field drift.'
Assert-Contains $managedTests 'RollbackFailureLocksPairUntilCleanupSucceeds' 'Managed tests must lock an auto-speed identity after rollback failure.'
Assert-Contains $managedTests 'PersistentProtectionRestoreFailureBlocksFallbackAndCanBeRetried' 'Managed tests must keep fallback blocked across persistent protection-restore failure and prove retry recovery.'
Assert-Contains $managedTests 'SharedProtectionFailureDoesNotPoisonAnUntouchedPatchSet' 'Managed tests must cover two patch sets sharing a pending protection recovery.'
Assert-Contains $managedTests 'ColdUnexpectedExternalValueBlocksFallbackWithoutCleanupOwnership' 'Managed tests must block fallback over a cold unexpected native value.'
Assert-Contains $managedTests 'FallbackInspectionBlocksExternalValuesWithoutWritingThem' 'Managed tests must cover external-value inspection before managed fallback.'
Assert-Contains $managedTests 'ExternalBlockerReturningToOriginalAllowsACompleteApply' 'Managed tests must clear an external blocker only after the native value returns to its original.'
Assert-Contains $managedTests 'NonOwnerReleaseIsANoOpAndDoesNotWriteSharedState' 'Managed tests must keep unsupported and repeated non-owner cleanup side-effect free.'
Assert-Contains $managedTests 'AcquireSetterFailureRestoresMembershipAndSharedState' 'Managed tests must roll back a failed shared-owner acquisition.'
Assert-Contains $managedTests 'ReleaseSetterFailureRestoresMembershipAndSharedState' 'Managed tests must roll back a failed shared-owner release.'
Assert-Contains $managedTests 'CoordinatorRetriesAnUncertainRollbackBeforeNonOwnerCleanupCompletes' 'Managed tests must retry an uncertain shared-state rollback during non-owner cleanup.'
Assert-Contains $managedTests 'FailedReconciliationBlocksActivationUntilAnExplicitRetrySucceeds' 'Managed tests must prove failed shared-state reconciliation blocks runtime activation.'
Assert-Contains $managedTests 'FailedLiveReconciliationSuspendsAnActiveRuntime' 'Managed tests must prove a live reconciliation failure closes the callback gate.'
Assert-Contains $managedTests 'AnyIncompleteManagedOwnershipTransitionBlocksActivation' 'Managed tests must cover every incomplete managed ownership synchronization combination.'
Assert-Contains $managedTests 'CompleteManagedOwnershipSynchronizationAllowsActivation' 'Managed tests must prove only complete managed ownership synchronization permits activation.'
Assert-Contains $managedTests 'RepeatedSourceIsThrottledButOtherSourcesRemainIndependent' 'Managed tests must cover per-source WalkingSpeed debug throttling.'
Assert-Contains $managedTests 'SuccessfulCleanupIsIdempotentAndResetsTheModeLatch' 'Managed tests must cover idempotent successful lifecycle cleanup.'
Assert-Contains $managedTests 'UnsupportedAndPartialLoadsRemainFailClosed' 'Managed tests must cover unsupported and partial load cleanup gates.'
Assert-Contains $managedTests 'LeaseRejectsDuplicateOwnersAndNonOwnerCleanupIsANoOp' 'Managed tests must reject duplicate plugin owners and keep non-owner cleanup inert.'
Assert-Contains $managedTests 'AwakeRegisteredComponentSurvivesAFactoryExceptionForExactCleanup' 'Managed tests must retain an Awake-registered component when AddComponent throws.'
Assert-Contains $managedTests 'EquivalentFactoryWrapperKeepsTheAwakeRegisteredComponent' 'Managed tests must map an equivalent AddComponent wrapper back to the exact Awake object.'
Assert-Contains $managedTests 'FactoryReturnWithoutAwakeRegistrationCannotBeConfirmed' 'Managed tests must reject AddComponent returns that never registered through Awake.'
Assert-Contains $managedTests 'FailedCleanupRetainsTheOwnerAndExactComponentForRetry' 'Managed tests must retain singleton ownership and exact cleanup state after false or thrown cleanup failures.'
Assert-Contains $managedTests 'CompatibilityFailureRunsCleanupWithoutAComponentBeforeRelease' 'Managed tests must release compatibility failures only after full component-free cleanup.'
Assert-Contains $managedTests 'UnexpectedComponentCannotRegisterOutsideTheCreationWindow' 'Managed tests must reject unexpected components outside the exact creation window.'

Assert-Contains $project '<BepInExPluginGuid>com\.abmcar\.farmtogether2\.qolmod</BepInExPluginGuid>' 'QoL project GUID changed unexpectedly.'
Assert-Contains $project '<Version>1\.0\.3</Version>' 'QoL project version must be 1.0.3.'
Assert-NotContains $project '<Target Name="CopyToGame"' 'QoL project must not embed a game deployment target.'

$localText = $qol + "`n" + $logic + "`n" + $project + "`n" + $testProject
Assert-NotContains $localText '(?i)([A-Z]:\\[^\r\n]*steamapps|/home/[^\r\n]*/steamapps|/Users/[^\r\n]*/steamapps)' 'QoL source and project must not contain a hardcoded Steam installation path.'

if ($manifest.schemaVersion -ne 1 -or
    $manifest.id -cne 'com.abmcar.farmtogether2.qolmod' -or
    $manifest.displayName -cne 'FarmTogether2.QoLMod' -or
    $manifest.assemblyName -cne 'FarmTogether2.QoLMod' -or
    $manifest.version -cne '1.0.3' -or
    $manifest.project -cne 'src/FarmTogether2.QoLMod/FarmTogether2.QoLMod.csproj' -or
    $manifest.installReadme -cne 'packaging/README_安装说明.txt' -or
    $manifest.supportedSteamBuild -cne '26706497') {
    throw 'mod.json identity or supported-build metadata mismatch.'
}

$testProjects = @($manifest.testProjects)
if ($testProjects.Count -ne 1 -or
    $testProjects[0] -cne 'tests/FarmTogether2.QoLMod.Tests/FarmTogether2.QoLMod.Tests.csproj') {
    throw 'QoL mod.json must declare its managed RuntimeLogic test project.'
}

$guardScripts = @($manifest.guardScripts)
if ($guardScripts.Count -ne 1 -or $guardScripts[0] -cne 'tests/RegressionGuards.ps1') {
    throw 'QoL mod.json must declare its repository-local regression guard.'
}

Write-Host '[qol-regression-guards] OK'
