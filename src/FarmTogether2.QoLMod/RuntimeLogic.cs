using System;
using System.Collections.Generic;

namespace FarmTogether2.QoLMod
{
    internal interface IRuntimeHashSource
    {
        bool TryGetSha256(string path, out string sha256, out string failure);
    }

    internal readonly struct RuntimeCompatibilityResult
    {
        internal RuntimeCompatibilityResult(bool compatible, string message)
        {
            Compatible = compatible;
            Message = message;
        }

        internal bool Compatible { get; }
        internal string Message { get; }
    }

    internal static class RuntimeCompatibilityVerifier
    {
        internal static RuntimeCompatibilityResult Verify(
            IRuntimeHashSource hashes,
            string gameAssemblyPath,
            string expectedGameAssemblySha256,
            string metadataPath,
            string expectedMetadataSha256)
        {
            if (hashes == null) throw new ArgumentNullException(nameof(hashes));

            if (!hashes.TryGetSha256(gameAssemblyPath, out string gameAssemblySha256, out string gameAssemblyFailure))
                return new RuntimeCompatibilityResult(false, "GameAssembly.dll verification failed: " + gameAssemblyFailure);
            if (!MatchesHash(gameAssemblySha256, expectedGameAssemblySha256))
            {
                return new RuntimeCompatibilityResult(
                    false,
                    $"GameAssembly.dll SHA256 mismatch: expected {expectedGameAssemblySha256}, found {gameAssemblySha256}.");
            }

            if (!hashes.TryGetSha256(metadataPath, out string metadataSha256, out string metadataFailure))
                return new RuntimeCompatibilityResult(false, "global-metadata.dat verification failed: " + metadataFailure);
            if (!MatchesHash(metadataSha256, expectedMetadataSha256))
            {
                return new RuntimeCompatibilityResult(
                    false,
                    $"global-metadata.dat SHA256 mismatch: expected {expectedMetadataSha256}, found {metadataSha256}.");
            }

            return new RuntimeCompatibilityResult(true, "Native files match Steam build 24184988.");
        }

        private static bool MatchesHash(string actual, string expected)
        {
            return !string.IsNullOrWhiteSpace(actual) &&
                   !string.IsNullOrWhiteSpace(expected) &&
                   string.Equals(actual.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    internal enum TractorRuntimeMode
    {
        Walk,
        ManualTractor,
        AutoTractor
    }

    internal sealed class TractorModeLatch
    {
        internal TractorRuntimeMode Mode { get; private set; }

        internal void Observe(bool usingVehicle, bool isAutoTractorState, bool isWorkGestureState)
        {
            if (isAutoTractorState)
            {
                Mode = TractorRuntimeMode.AutoTractor;
                return;
            }

            if (Mode == TractorRuntimeMode.AutoTractor && usingVehicle && isWorkGestureState)
                return;

            Mode = usingVehicle ? TractorRuntimeMode.ManualTractor : TractorRuntimeMode.Walk;
        }

        internal void Reset()
        {
            Mode = TractorRuntimeMode.Walk;
        }
    }

    internal sealed class RuntimeLifecycleState
    {
        private volatile bool _runtimeActive;
        private volatile bool _runtimeStateReady;
        private volatile bool _runtimeReconciled;

        internal bool RuntimeActive => _runtimeActive;
        internal bool RuntimeStateReady => _runtimeStateReady;
        internal bool RuntimeReconciled => _runtimeReconciled;

        internal void BeginLoad()
        {
            _runtimeActive = false;
            _runtimeStateReady = false;
            _runtimeReconciled = false;
        }

        internal void MarkStateReady()
        {
            _runtimeStateReady = true;
        }

        internal void RecordReconcileResult(bool succeeded)
        {
            if (!_runtimeStateReady)
                throw new InvalidOperationException("Runtime state cannot be reconciled before initialization is ready.");

            _runtimeReconciled = succeeded;
            if (!succeeded)
                _runtimeActive = false;
        }

        internal void Activate()
        {
            if (!_runtimeStateReady)
                throw new InvalidOperationException("Runtime state cannot become active before initialization is ready.");
            if (!_runtimeReconciled)
                throw new InvalidOperationException("Runtime state cannot become active before reconciliation succeeds.");
            _runtimeActive = true;
        }

        internal void BeginCleanup()
        {
            _runtimeActive = false;
            _runtimeStateReady = false;
            _runtimeReconciled = false;
        }

        internal void CompleteCleanup(TractorModeLatch modeLatch)
        {
            if (modeLatch == null) throw new ArgumentNullException(nameof(modeLatch));
            BeginCleanup();
            modeLatch.Reset();
        }
    }

    internal readonly struct ManagedOwnershipReconcileResult
    {
        internal ManagedOwnershipReconcileResult(
            bool walkingSpeedSynchronized,
            bool autoSpeedPairsSynchronized,
            bool limitTractorSpeedSynchronized,
            bool autoStopSynchronized)
        {
            WalkingSpeedSynchronized = walkingSpeedSynchronized;
            AutoSpeedPairsSynchronized = autoSpeedPairsSynchronized;
            LimitTractorSpeedSynchronized = limitTractorSpeedSynchronized;
            AutoStopSynchronized = autoStopSynchronized;
        }

        internal bool WalkingSpeedSynchronized { get; }
        internal bool AutoSpeedPairsSynchronized { get; }
        internal bool LimitTractorSpeedSynchronized { get; }
        internal bool AutoStopSynchronized { get; }

        internal bool Succeeded =>
            WalkingSpeedSynchronized &&
            AutoSpeedPairsSynchronized &&
            LimitTractorSpeedSynchronized &&
            AutoStopSynchronized;
    }

    internal sealed class PerSourceLogThrottle
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, float> _lastLogs =
            new Dictionary<string, float>(StringComparer.Ordinal);

        internal bool ShouldLog(string source, float now, float intervalSeconds)
        {
            if (string.IsNullOrWhiteSpace(source))
                throw new ArgumentException("A log source is required.", nameof(source));
            if (float.IsNaN(now) || float.IsInfinity(now))
                throw new ArgumentOutOfRangeException(nameof(now));
            if (float.IsNaN(intervalSeconds) || float.IsInfinity(intervalSeconds) || intervalSeconds < 0f)
                throw new ArgumentOutOfRangeException(nameof(intervalSeconds));

            lock (_sync)
            {
                if (_lastLogs.TryGetValue(source, out float last) &&
                    now >= last &&
                    now - last < intervalSeconds)
                {
                    return false;
                }

                _lastLogs[source] = now;
                return true;
            }
        }

        internal void Reset()
        {
            lock (_sync)
                _lastLogs.Clear();
        }
    }

    internal sealed class RuntimeOwnerLease<TOwner, TComponent>
        where TOwner : class
        where TComponent : class
    {
        private readonly object _sync = new object();
        private TOwner? _owner;
        private TComponent? _component;
        private bool _componentCreationInProgress;

        internal bool TryAcquire(TOwner owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));

            lock (_sync)
            {
                if (_owner != null)
                    return false;

                _owner = owner;
                return true;
            }
        }

        internal bool TryBeginComponentCreation(TOwner owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));

            lock (_sync)
            {
                if (!ReferenceEquals(_owner, owner) ||
                    _component != null ||
                    _componentCreationInProgress)
                {
                    return false;
                }

                _componentCreationInProgress = true;
                return true;
            }
        }

        internal bool TryRegisterCreatingComponent(TComponent component)
        {
            if (component == null) throw new ArgumentNullException(nameof(component));

            lock (_sync)
            {
                if (_owner == null || !_componentCreationInProgress)
                    return false;

                if (_component == null)
                {
                    _component = component;
                    return true;
                }

                return ReferenceEquals(_component, component);
            }
        }

        internal void EndComponentCreation(TOwner owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));

            lock (_sync)
            {
                if (ReferenceEquals(_owner, owner))
                    _componentCreationInProgress = false;
            }
        }

        internal bool TryConfirmComponent(
            TOwner owner,
            TComponent component,
            out TComponent ownedComponent,
            Func<TComponent, TComponent, bool>? sameComponent = null)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (component == null) throw new ArgumentNullException(nameof(component));

            lock (_sync)
            {
                if (!ReferenceEquals(_owner, owner))
                {
                    ownedComponent = null!;
                    return false;
                }

                if (_component == null)
                {
                    ownedComponent = null!;
                    return false;
                }

                bool confirmed = ReferenceEquals(_component, component) ||
                    (sameComponent != null && sameComponent(_component, component));
                ownedComponent = confirmed ? _component : null!;
                return confirmed;
            }
        }

        internal bool TryCleanupAndRelease(
            TOwner owner,
            Func<TComponent?, bool> cleanup)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (cleanup == null) throw new ArgumentNullException(nameof(cleanup));

            lock (_sync)
            {
                if (!ReferenceEquals(_owner, owner))
                    return false;

                bool cleanupSucceeded;
                try
                {
                    cleanupSucceeded = cleanup(_component);
                }
                catch
                {
                    return false;
                }

                if (!cleanupSucceeded)
                    return false;

                _componentCreationInProgress = false;
                _component = null;
                _owner = null;
                return true;
            }
        }
    }

    internal static class RuntimeFeaturePolicy
    {
        internal static bool ShouldOwnWorkThrottle(bool enabled, bool bypassWorkThrottle, bool respectAntiCheatCap)
        {
            return enabled && bypassWorkThrottle && !respectAntiCheatCap;
        }

        internal static bool ShouldApplyAutoNativeClamp(bool enabled, bool enableAutoInternalClampPatch, bool respectAntiCheatCap)
        {
            return enabled && enableAutoInternalClampPatch && !respectAntiCheatCap;
        }

        internal static bool ShouldApplyMovementNativeCap(bool enabled, bool respectAntiCheatCap, float requestedCap, float vanillaCap)
        {
            return enabled && !respectAntiCheatCap && requestedCap > vanillaCap + 0.001f;
        }

        internal static bool ShouldUseAutoFieldFallback(bool enabled, bool enableAutoMovementBoost, bool autoNativeClampActive)
        {
            return enabled && enableAutoMovementBoost && !autoNativeClampActive;
        }

        internal static bool ShouldApplyManualPhysicalBoost(
            bool enabled,
            bool enableMovementBoost,
            bool enableManualPhysicalMovementBoost,
            TractorRuntimeMode mode)
        {
            return enabled && enableMovementBoost && enableManualPhysicalMovementBoost &&
                   mode == TractorRuntimeMode.ManualTractor;
        }

        internal static bool ShouldApplyAutoPhysicalBoost(
            bool enabled,
            bool enableAutoMovementBoost,
            bool enableAutoPhysicalMovementBoost)
        {
            return enabled && enableAutoMovementBoost && enableAutoPhysicalMovementBoost;
        }

        internal static bool ShouldApplyAutoStopBoost(
            bool enabled,
            bool enableAutoStopBoost,
            bool respectAntiCheatCap)
        {
            return enabled && enableAutoStopBoost && !respectAntiCheatCap;
        }
    }

    internal static class SharedOwnerTransaction
    {
        internal static bool TrySetOwner(
            IDictionary<string, bool> owners,
            string owner,
            bool want,
            bool forceWriteWhenUnchanged,
            Action<bool> writeSharedState,
            out bool sharedWant,
            out bool writeAttempted,
            out bool sharedStateUncertain,
            out string failure)
        {
            if (owners == null) throw new ArgumentNullException(nameof(owners));
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (writeSharedState == null) throw new ArgumentNullException(nameof(writeSharedState));

            bool hadOwner = owners.TryGetValue(owner, out bool previousOwnerValue);
            bool previousSharedWant = owners.Count > 0;
            if (!want && !hadOwner && !forceWriteWhenUnchanged)
            {
                sharedWant = previousSharedWant;
                writeAttempted = false;
                sharedStateUncertain = false;
                failure = string.Empty;
                return true;
            }

            if (want) owners[owner] = true;
            else owners.Remove(owner);
            sharedWant = owners.Count > 0;
            writeAttempted = true;

            try
            {
                writeSharedState(sharedWant);
                sharedStateUncertain = false;
                failure = string.Empty;
                return true;
            }
            catch (Exception primary)
            {
                if (hadOwner) owners[owner] = previousOwnerValue;
                else owners.Remove(owner);
                sharedWant = previousSharedWant;

                try
                {
                    writeSharedState(previousSharedWant);
                    sharedStateUncertain = false;
                    failure = "Shared-state write failed; membership and the previous shared value were restored: " + primary.Message;
                }
                catch (Exception rollback)
                {
                    sharedStateUncertain = true;
                    failure = new AggregateException(
                        "Shared-state write failed; membership was restored but shared-state rollback also failed.",
                        primary,
                        rollback).Message;
                }
                return false;
            }
        }
    }

    internal sealed class SharedOwnerCoordinator
    {
        private bool _recoveryPending;

        internal bool RecoveryPending => _recoveryPending;

        internal bool TrySetOwner(
            IDictionary<string, bool> owners,
            string owner,
            bool want,
            Action<bool> writeSharedState,
            out bool sharedWant,
            out bool writeAttempted,
            out string failure)
        {
            bool result = SharedOwnerTransaction.TrySetOwner(
                owners,
                owner,
                want,
                _recoveryPending,
                writeSharedState,
                out sharedWant,
                out writeAttempted,
                out bool sharedStateUncertain,
                out failure);
            _recoveryPending = sharedStateUncertain;
            return result;
        }
    }

    internal readonly struct FloatPair
    {
        internal FloatPair(float first, float second)
        {
            First = first;
            Second = second;
        }

        internal float First { get; }
        internal float Second { get; }
    }

    internal readonly struct FloatPairPlan
    {
        internal FloatPairPlan(FloatPair live, FloatPair stableBase)
        {
            Live = live;
            StableBase = stableBase;
        }

        internal FloatPair Live { get; }
        internal FloatPair StableBase { get; }
    }

    internal sealed class StableFloatPairTracker<TKey> where TKey : notnull
    {
        private readonly Dictionary<TKey, State> _states = new Dictionary<TKey, State>();

        internal bool Contains(TKey key)
        {
            return _states.ContainsKey(key);
        }

        internal bool IsUncertain(TKey key)
        {
            return _states.TryGetValue(key, out State state) && state.Uncertain;
        }

        internal FloatPairPlan PlanBoost(TKey key, FloatPair live)
        {
            if (!_states.TryGetValue(key, out State state))
                return new FloatPairPlan(live, live);

            float firstBase = Approximately(live.First, state.LastWritten.First)
                ? state.StableBase.First
                : live.First;
            float secondBase = Approximately(live.Second, state.LastWritten.Second)
                ? state.StableBase.Second
                : live.Second;
            return new FloatPairPlan(live, new FloatPair(firstBase, secondBase));
        }

        internal void CommitBoost(TKey key, FloatPair stableBase, FloatPair written)
        {
            _states[key] = new State(stableBase, written, false);
        }

        internal void MarkUncertain(TKey key, FloatPair stableBase, FloatPair attemptedWrite)
        {
            _states[key] = new State(stableBase, attemptedWrite, true);
        }

        internal void MarkUncertain(TKey key)
        {
            if (_states.TryGetValue(key, out State state))
                _states[key] = new State(state.StableBase, state.LastWritten, true);
        }

        internal bool TryPlanRestore(TKey key, FloatPair live, out FloatPair target)
        {
            if (!_states.TryGetValue(key, out State state))
            {
                target = live;
                return false;
            }

            target = new FloatPair(
                Approximately(live.First, state.LastWritten.First) ? state.StableBase.First : live.First,
                Approximately(live.Second, state.LastWritten.Second) ? state.StableBase.Second : live.Second);
            return true;
        }

        internal void CommitRestore(TKey key)
        {
            _states.Remove(key);
        }

        private static bool Approximately(float left, float right)
        {
            return Math.Abs(left - right) < 0.0001f;
        }

        private readonly struct State
        {
            internal State(FloatPair stableBase, FloatPair lastWritten, bool uncertain)
            {
                StableBase = stableBase;
                LastWritten = lastWritten;
                Uncertain = uncertain;
            }

            internal FloatPair StableBase { get; }
            internal FloatPair LastWritten { get; }
            internal bool Uncertain { get; }
        }
    }

    internal readonly struct FloatPairTransactionResult
    {
        internal FloatPairTransactionResult(bool success, bool rollbackSucceeded, string message)
        {
            Success = success;
            RollbackSucceeded = rollbackSucceeded;
            Message = message;
        }

        internal bool Success { get; }
        internal bool RollbackSucceeded { get; }
        internal string Message { get; }
    }

    internal static class FloatPairTransaction
    {
        internal static FloatPairTransactionResult TryWrite(
            FloatPair current,
            FloatPair target,
            Action<float> writeFirst,
            Action<float> writeSecond)
        {
            bool firstAttempted = false;
            bool secondAttempted = false;
            try
            {
                if (!Approximately(current.First, target.First))
                {
                    firstAttempted = true;
                    writeFirst(target.First);
                }

                if (!Approximately(current.Second, target.Second))
                {
                    secondAttempted = true;
                    writeSecond(target.Second);
                }

                return new FloatPairTransactionResult(true, true, "Float-pair transaction succeeded.");
            }
            catch (Exception primary)
            {
                var failures = new List<Exception> { primary };
                if (secondAttempted)
                {
                    try { writeSecond(current.Second); }
                    catch (Exception rollback) { failures.Add(rollback); }
                }
                if (firstAttempted)
                {
                    try { writeFirst(current.First); }
                    catch (Exception rollback) { failures.Add(rollback); }
                }

                string message = "Float-pair transaction failed: " + primary.Message;
                if (failures.Count > 1)
                {
                    var rollbackMessages = new List<string>();
                    for (int index = 1; index < failures.Count; index++)
                        rollbackMessages.Add(failures[index].Message);
                    message += " Rollback failures: " + string.Join("; ", rollbackMessages);
                }

                return new FloatPairTransactionResult(false, failures.Count == 1, message);
            }
        }

        private static bool Approximately(float left, float right)
        {
            return Math.Abs(left - right) < 0.0001f;
        }
    }

    internal interface INativeFloatMemory
    {
        bool ProtectionUncertain { get; }
        bool IsRangeValid(int rva, int byteCount);
        bool TryRecoverProtection(out string failure);
        float Read(int rva);
        void Write(int rva, float value);
    }

    internal readonly struct NativeFloatPatchTarget
    {
        internal NativeFloatPatchTarget(int rva, float originalValue, string label)
        {
            if (rva < 0) throw new ArgumentOutOfRangeException(nameof(rva));
            Rva = rva;
            OriginalValue = originalValue;
            Label = label ?? throw new ArgumentNullException(nameof(label));
        }

        internal int Rva { get; }
        internal float OriginalValue { get; }
        internal string Label { get; }
    }

    internal readonly struct NativeFloatPatchSetResult
    {
        internal NativeFloatPatchSetResult(bool success, bool active, string message, bool uncertain = false)
        {
            Success = success;
            Active = active;
            Message = message;
            Uncertain = uncertain;
        }

        internal bool Success { get; }
        internal bool Active { get; }
        internal string Message { get; }
        internal bool Uncertain { get; }
    }

    internal sealed class NativeFloatPatchSet
    {
        private const int FloatByteCount = sizeof(float);
        private readonly INativeFloatMemory _memory;
        private readonly NativeFloatPatchTarget[] _targets;
        private float[]? _appliedValues;
        private bool[]? _externalTargets;
        private float[]? _uncertainAttemptedValues;
        private bool _stateUncertain;

        internal NativeFloatPatchSet(INativeFloatMemory memory, params NativeFloatPatchTarget[] targets)
        {
            _memory = memory ?? throw new ArgumentNullException(nameof(memory));
            if (targets == null || targets.Length == 0)
                throw new ArgumentException("At least one native float target is required.", nameof(targets));
            _targets = (NativeFloatPatchTarget[])targets.Clone();
        }

        internal bool HasCleanupObligation =>
            _appliedValues != null || _stateUncertain || _memory.ProtectionUncertain;

        internal NativeFloatPatchSetResult Reconcile(bool enabled, params float[] desiredValues)
        {
            if (_memory.ProtectionUncertain && !_memory.TryRecoverProtection(out string protectionFailure))
            {
                return new NativeFloatPatchSetResult(
                    false,
                    true,
                    "Native memory protection recovery failed: " + protectionFailure,
                    true);
            }

            if (!enabled)
                return Restore();
            if (desiredValues == null || desiredValues.Length != _targets.Length)
                throw new ArgumentException("Desired value count must match the native target count.", nameof(desiredValues));
            return Apply(desiredValues);
        }

        internal NativeFloatPatchSetResult InspectForExternalValues()
        {
            if (_memory.ProtectionUncertain && !_memory.TryRecoverProtection(out string protectionFailure))
            {
                return new NativeFloatPatchSetResult(
                    false,
                    true,
                    "Native memory protection recovery failed: " + protectionFailure,
                    true);
            }

            if (_appliedValues != null || _stateUncertain)
            {
                NativeFloatPatchSetResult cleanup = Restore();
                if (cleanup.Active || HasCleanupObligation)
                    return cleanup;
            }

            if (!TryReadAll(out float[] current, out string readFailure))
                return new NativeFloatPatchSetResult(false, true, readFailure, true);

            RememberExternalTargets(current);
            if (HasExternalTargets())
            {
                return new NativeFloatPatchSetResult(
                    false,
                    true,
                    DescribeExternalTargets(current));
            }

            _externalTargets = null;
            return new NativeFloatPatchSetResult(true, false, "Native targets are original; managed fallback is safe.");
        }

        private NativeFloatPatchSetResult Apply(float[] desiredValues)
        {
            if (!TryReadAll(out float[] current, out string readFailure))
            {
                return new NativeFloatPatchSetResult(
                    false,
                    true,
                    readFailure,
                    true);
            }

            bool hasExternalTargets = false;
            for (int index = 0; index < _targets.Length; index++)
            {
                bool owned =
                    (_appliedValues != null && Matches(current[index], _appliedValues[index], 0.000001f)) ||
                    (_stateUncertain && _uncertainAttemptedValues != null &&
                     Matches(current[index], _uncertainAttemptedValues[index], 0.000001f));
                bool original = Matches(current[index], _targets[index].OriginalValue, 0.001f);
                if (!owned && !original)
                    hasExternalTargets = true;
            }

            if (hasExternalTargets)
            {
                if (_appliedValues != null || _stateUncertain)
                    return Restore();

                RememberExternalTargets(current);
                return new NativeFloatPatchSetResult(
                    false,
                    true,
                    DescribeExternalTargets(current));
            }

            _externalTargets = null;
            if (!TryWriteTransaction(current, desiredValues, out string writeFailure, out bool stateUncertain))
            {
                _stateUncertain |= stateUncertain;
                if (stateUncertain)
                    _uncertainAttemptedValues = (float[])desiredValues.Clone();
                return new NativeFloatPatchSetResult(
                    false,
                    _appliedValues != null || _stateUncertain,
                    writeFailure,
                    _stateUncertain);
            }

            _appliedValues = (float[])desiredValues.Clone();
            _externalTargets = null;
            _uncertainAttemptedValues = null;
            _stateUncertain = false;
            return new NativeFloatPatchSetResult(true, true, "Native float patch set is active.");
        }

        private NativeFloatPatchSetResult Restore()
        {
            if (_appliedValues == null)
            {
                if (_stateUncertain)
                {
                    if (_uncertainAttemptedValues != null)
                        return RestoreUncertainAttempt();
                    return new NativeFloatPatchSetResult(
                        false,
                        true,
                        "Native float state is uncertain after a rollback failure; managed fallback remains disabled.",
                        true);
                }

                if (HasExternalTargets())
                    return RecheckExternalTargets();

                return new NativeFloatPatchSetResult(true, false, "Native float patch set is inactive.");
            }

            if (!TryReadAll(out float[] current, out string readFailure))
                return new NativeFloatPatchSetResult(false, true, readFailure, true);

            float[] restoreValues = (float[])current.Clone();
            var drifted = new List<string>();
            var externalTargets = new bool[_targets.Length];
            for (int index = 0; index < _targets.Length; index++)
            {
                bool matchesOwnedValue = Matches(current[index], _appliedValues[index], 0.000001f);
                bool matchesUncertainAttempt =
                    _stateUncertain &&
                    _uncertainAttemptedValues != null &&
                    Matches(current[index], _uncertainAttemptedValues[index], 0.000001f);
                if (matchesOwnedValue || matchesUncertainAttempt)
                    restoreValues[index] = _targets[index].OriginalValue;
                else if (!Matches(current[index], _targets[index].OriginalValue, 0.001f))
                {
                    drifted.Add(_targets[index].Label);
                    externalTargets[index] = true;
                }
            }

            if (!TryWriteTransaction(current, restoreValues, out string writeFailure, out bool stateUncertain))
            {
                _stateUncertain |= stateUncertain;
                return new NativeFloatPatchSetResult(false, true, writeFailure, _stateUncertain);
            }

            _appliedValues = null;
            _stateUncertain = false;
            _uncertainAttemptedValues = null;
            _externalTargets = HasAny(externalTargets) ? externalTargets : null;
            if (drifted.Count != 0)
            {
                return new NativeFloatPatchSetResult(
                    false,
                    true,
                    "Native values changed outside this patch set; preserved externally changed targets: " +
                    string.Join(", ", drifted) + ".");
            }

            return new NativeFloatPatchSetResult(true, false, "Native float patch set was restored exactly.");
        }

        private NativeFloatPatchSetResult RestoreUncertainAttempt()
        {
            if (!TryReadAll(out float[] current, out string readFailure))
                return new NativeFloatPatchSetResult(false, true, readFailure, true);

            float[] restoreValues = (float[])current.Clone();
            var unmatched = new List<string>();
            var externalTargets = new bool[_targets.Length];
            for (int index = 0; index < _targets.Length; index++)
            {
                if (Matches(current[index], _uncertainAttemptedValues![index], 0.000001f) ||
                    Matches(current[index], _targets[index].OriginalValue, 0.001f))
                {
                    restoreValues[index] = _targets[index].OriginalValue;
                }
                else
                {
                    unmatched.Add(_targets[index].Label);
                    externalTargets[index] = true;
                }
            }

            if (!TryWriteTransaction(current, restoreValues, out string writeFailure, out bool stateUncertain))
            {
                _stateUncertain = true;
                return new NativeFloatPatchSetResult(false, true, writeFailure, stateUncertain || _stateUncertain);
            }

            _stateUncertain = false;
            _uncertainAttemptedValues = null;
            _externalTargets = HasAny(externalTargets) ? externalTargets : null;
            if (unmatched.Count != 0)
            {
                return new NativeFloatPatchSetResult(
                    false,
                    true,
                    "Native values changed outside this patch set; preserved externally changed targets: " +
                    string.Join(", ", unmatched) + ".");
            }

            return new NativeFloatPatchSetResult(true, false, "Uncertain native write state was restored exactly.");
        }

        private void RememberExternalTargets(float[] current)
        {
            _externalTargets = new bool[_targets.Length];
            for (int index = 0; index < _targets.Length; index++)
            {
                _externalTargets[index] =
                    !Matches(current[index], _targets[index].OriginalValue, 0.001f);
            }
        }

        private NativeFloatPatchSetResult RecheckExternalTargets()
        {
            if (!TryReadAll(out float[] current, out string readFailure))
                return new NativeFloatPatchSetResult(false, true, readFailure, true);

            var remaining = new List<string>();
            for (int index = 0; index < _targets.Length; index++)
            {
                bool external = !Matches(current[index], _targets[index].OriginalValue, 0.001f);
                _externalTargets![index] = external;
                if (external)
                {
                    remaining.Add(_targets[index].Label);
                }
            }

            if (remaining.Count != 0)
            {
                return new NativeFloatPatchSetResult(
                    false,
                    true,
                    "Preserved external native values and blocked managed fallback: " +
                    string.Join(", ", remaining) + ".");
            }

            _externalTargets = null;
            return new NativeFloatPatchSetResult(true, false, "Native float patch set is inactive.");
        }

        private bool HasExternalTargets()
        {
            return _externalTargets != null && HasAny(_externalTargets);
        }

        private string DescribeExternalTargets(float[] current)
        {
            var descriptions = new List<string>();
            for (int index = 0; index < _targets.Length; index++)
            {
                if (!Matches(current[index], _targets[index].OriginalValue, 0.001f))
                {
                    descriptions.Add(
                        $"{_targets[index].Label} at RVA 0x{_targets[index].Rva:X}={current[index]:F6}");
                }
            }
            return "Preserved external native values and blocked managed fallback: " +
                   string.Join(", ", descriptions) + ".";
        }

        private static bool HasAny(bool[]? values)
        {
            if (values == null)
                return false;
            for (int index = 0; index < values.Length; index++)
            {
                if (values[index])
                    return true;
            }
            return false;
        }

        private bool TryReadAll(out float[] values, out string failure)
        {
            values = Array.Empty<float>();
            for (int index = 0; index < _targets.Length; index++)
            {
                if (!_memory.IsRangeValid(_targets[index].Rva, FloatByteCount))
                {
                    failure = $"{_targets[index].Label} RVA 0x{_targets[index].Rva:X} is outside GameAssembly.dll.";
                    return false;
                }
            }

            values = new float[_targets.Length];
            try
            {
                for (int index = 0; index < _targets.Length; index++)
                    values[index] = _memory.Read(_targets[index].Rva);
                failure = string.Empty;
                return true;
            }
            catch (Exception error)
            {
                failure = "Could not read native float patch set: " + error.Message;
                return false;
            }
        }

        private bool TryWriteTransaction(
            float[] current,
            float[] target,
            out string failure,
            out bool stateUncertain)
        {
            var written = new List<int>();
            try
            {
                for (int index = 0; index < _targets.Length; index++)
                {
                    if (Matches(current[index], target[index], 0.000001f))
                        continue;

                    written.Add(index);
                    _memory.Write(_targets[index].Rva, target[index]);
                    float verified = _memory.Read(_targets[index].Rva);
                    if (!Matches(verified, target[index], 0.000001f))
                        throw new InvalidOperationException($"{_targets[index].Label} write verification failed.");
                }

                failure = string.Empty;
                stateUncertain = false;
                return true;
            }
            catch (Exception primary)
            {
                var rollbackFailures = new List<string>();
                for (int position = written.Count - 1; position >= 0; position--)
                {
                    int index = written[position];
                    try
                    {
                        _memory.Write(_targets[index].Rva, current[index]);
                        float verified = _memory.Read(_targets[index].Rva);
                        if (!Matches(verified, current[index], 0.000001f))
                            throw new InvalidOperationException("rollback verification failed");
                    }
                    catch (Exception rollback)
                    {
                        rollbackFailures.Add($"{_targets[index].Label}: {rollback.Message}");
                    }
                }

                failure = "Native float patch transaction failed: " + primary.Message;
                if (rollbackFailures.Count != 0)
                    failure += " Rollback failures: " + string.Join("; ", rollbackFailures);
                stateUncertain = rollbackFailures.Count != 0;
                return false;
            }
        }

        private static bool Matches(float value, float expected, float tolerance)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) && Math.Abs(value - expected) <= tolerance;
        }
    }
}
