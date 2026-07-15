using System;
using System.Collections.Generic;
using Xunit;

namespace FarmTogether2.QoLMod;

public sealed class RuntimeCompatibilityVerifierTests
{
    [Fact]
    public void MatchingNativeHashesEnableCompatibility()
    {
        var hashes = new FakeRuntimeHashSource(
            ("GameAssembly.dll", "aa11"),
            ("global-metadata.dat", "bb22"));

        RuntimeCompatibilityResult result = RuntimeCompatibilityVerifier.Verify(
            hashes,
            "GameAssembly.dll",
            "AA11",
            "global-metadata.dat",
            "BB22");

        Assert.True(result.Compatible);
    }

    [Fact]
    public void MissingOrMismatchedNativeHashFailsClosed()
    {
        var mismatch = new FakeRuntimeHashSource(
            ("GameAssembly.dll", "wrong"),
            ("global-metadata.dat", "bb22"));
        Assert.False(RuntimeCompatibilityVerifier.Verify(
            mismatch,
            "GameAssembly.dll",
            "aa11",
            "global-metadata.dat",
            "bb22").Compatible);

        var missing = new FakeRuntimeHashSource(("GameAssembly.dll", "aa11"));
        Assert.False(RuntimeCompatibilityVerifier.Verify(
            missing,
            "GameAssembly.dll",
            "aa11",
            "global-metadata.dat",
            "bb22").Compatible);
    }

    private sealed class FakeRuntimeHashSource : IRuntimeHashSource
    {
        private readonly Dictionary<string, string> _hashes = new(StringComparer.Ordinal);

        internal FakeRuntimeHashSource(params (string Path, string Hash)[] hashes)
        {
            foreach ((string path, string hash) in hashes)
                _hashes[path] = hash;
        }

        public bool TryGetSha256(string path, out string sha256, out string failure)
        {
            if (_hashes.TryGetValue(path, out string? value))
            {
                sha256 = value;
                failure = string.Empty;
                return true;
            }

            sha256 = string.Empty;
            failure = "missing";
            return false;
        }
    }
}

public sealed class TractorModeLatchTests
{
    [Fact]
    public void AutoLatchSurvivesWorkGestureAndBlocksManualPhysicalPolicy()
    {
        var latch = new TractorModeLatch();
        latch.Observe(usingVehicle: true, isAutoTractorState: true, isWorkGestureState: false);
        latch.Observe(usingVehicle: true, isAutoTractorState: false, isWorkGestureState: true);

        Assert.Equal(TractorRuntimeMode.AutoTractor, latch.Mode);
        Assert.False(RuntimeFeaturePolicy.ShouldApplyManualPhysicalBoost(
            enabled: true,
            enableMovementBoost: true,
            enableManualPhysicalMovementBoost: true,
            latch.Mode));
    }

    [Fact]
    public void ClearManualFrameEndsAutoLatch()
    {
        var latch = new TractorModeLatch();
        latch.Observe(usingVehicle: true, isAutoTractorState: true, isWorkGestureState: false);
        latch.Observe(usingVehicle: true, isAutoTractorState: false, isWorkGestureState: false);

        Assert.Equal(TractorRuntimeMode.ManualTractor, latch.Mode);
        Assert.True(RuntimeFeaturePolicy.ShouldApplyManualPhysicalBoost(true, true, true, latch.Mode));
    }

    [Fact]
    public void LeavingVehicleClearsAutoLatch()
    {
        var latch = new TractorModeLatch();
        latch.Observe(usingVehicle: true, isAutoTractorState: true, isWorkGestureState: false);
        latch.Observe(usingVehicle: false, isAutoTractorState: false, isWorkGestureState: true);

        Assert.Equal(TractorRuntimeMode.Walk, latch.Mode);
    }

    [Fact]
    public void ResetClearsAStaleModeBeforeReload()
    {
        var latch = new TractorModeLatch();
        latch.Observe(usingVehicle: true, isAutoTractorState: true, isWorkGestureState: false);

        latch.Reset();

        Assert.Equal(TractorRuntimeMode.Walk, latch.Mode);
    }
}

public sealed class RuntimeLifecycleStateTests
{
    [Fact]
    public void SuccessfulCleanupIsIdempotentAndResetsTheModeLatch()
    {
        var lifecycle = new RuntimeLifecycleState();
        var latch = new TractorModeLatch();
        latch.Observe(usingVehicle: true, isAutoTractorState: true, isWorkGestureState: false);
        lifecycle.BeginLoad();
        lifecycle.MarkStateReady();
        lifecycle.RecordReconcileResult(true);
        lifecycle.Activate();
        Assert.True(lifecycle.RuntimeActive);

        lifecycle.BeginCleanup();
        lifecycle.CompleteCleanup(latch);
        lifecycle.CompleteCleanup(latch);

        Assert.False(lifecycle.RuntimeActive);
        Assert.False(lifecycle.RuntimeStateReady);
        Assert.False(lifecycle.RuntimeReconciled);
        Assert.Equal(TractorRuntimeMode.Walk, latch.Mode);
    }

    [Fact]
    public void UnsupportedAndPartialLoadsRemainFailClosed()
    {
        var lifecycle = new RuntimeLifecycleState();
        var latch = new TractorModeLatch();

        lifecycle.BeginLoad();
        Assert.False(lifecycle.RuntimeActive);
        Assert.False(lifecycle.RuntimeStateReady);
        lifecycle.BeginCleanup();
        lifecycle.CompleteCleanup(latch);

        lifecycle.BeginLoad();
        lifecycle.MarkStateReady();
        lifecycle.BeginCleanup();
        lifecycle.CompleteCleanup(latch);

        Assert.False(lifecycle.RuntimeActive);
        Assert.False(lifecycle.RuntimeStateReady);
    }

    [Fact]
    public void ActivationRequiresReadyRuntimeState()
    {
        var lifecycle = new RuntimeLifecycleState();
        lifecycle.BeginLoad();

        Assert.Throws<InvalidOperationException>(lifecycle.Activate);
        Assert.False(lifecycle.RuntimeActive);
    }

    [Fact]
    public void FailedReconciliationBlocksActivationUntilAnExplicitRetrySucceeds()
    {
        var lifecycle = new RuntimeLifecycleState();
        lifecycle.BeginLoad();
        lifecycle.MarkStateReady();

        lifecycle.RecordReconcileResult(false);
        Assert.False(lifecycle.RuntimeReconciled);
        Assert.Throws<InvalidOperationException>(lifecycle.Activate);
        Assert.False(lifecycle.RuntimeActive);

        lifecycle.RecordReconcileResult(true);
        Assert.True(lifecycle.RuntimeReconciled);
        lifecycle.Activate();
        Assert.True(lifecycle.RuntimeActive);
    }

    [Fact]
    public void FailedLiveReconciliationSuspendsAnActiveRuntime()
    {
        var lifecycle = new RuntimeLifecycleState();
        lifecycle.BeginLoad();
        lifecycle.MarkStateReady();
        lifecycle.RecordReconcileResult(true);
        lifecycle.Activate();

        lifecycle.RecordReconcileResult(false);

        Assert.False(lifecycle.RuntimeActive);
        Assert.False(lifecycle.RuntimeReconciled);
    }
}

public sealed class ManagedOwnershipReconcileResultTests
{
    public static IEnumerable<object[]> IncompleteSynchronizationMatrix()
    {
        for (int mask = 0; mask < 15; mask++)
        {
            yield return new object[]
            {
                (mask & 1) != 0,
                (mask & 2) != 0,
                (mask & 4) != 0,
                (mask & 8) != 0
            };
        }
    }

    [Theory]
    [MemberData(nameof(IncompleteSynchronizationMatrix))]
    public void AnyIncompleteManagedOwnershipTransitionBlocksActivation(
        bool walkingSpeedSynchronized,
        bool autoSpeedPairsSynchronized,
        bool limitTractorSpeedSynchronized,
        bool autoStopSynchronized)
    {
        var result = new ManagedOwnershipReconcileResult(
            walkingSpeedSynchronized,
            autoSpeedPairsSynchronized,
            limitTractorSpeedSynchronized,
            autoStopSynchronized);
        var lifecycle = new RuntimeLifecycleState();
        lifecycle.BeginLoad();
        lifecycle.MarkStateReady();

        lifecycle.RecordReconcileResult(result.Succeeded);

        Assert.False(result.Succeeded);
        Assert.False(lifecycle.RuntimeReconciled);
        Assert.False(lifecycle.RuntimeActive);
        Assert.Throws<InvalidOperationException>(lifecycle.Activate);
    }

    [Fact]
    public void CompleteManagedOwnershipSynchronizationAllowsActivation()
    {
        var result = new ManagedOwnershipReconcileResult(true, true, true, true);
        var lifecycle = new RuntimeLifecycleState();
        lifecycle.BeginLoad();
        lifecycle.MarkStateReady();

        lifecycle.RecordReconcileResult(result.Succeeded);
        lifecycle.Activate();

        Assert.True(result.Succeeded);
        Assert.True(lifecycle.RuntimeReconciled);
        Assert.True(lifecycle.RuntimeActive);
    }
}

public sealed class PerSourceLogThrottleTests
{
    [Fact]
    public void RepeatedSourceIsThrottledButOtherSourcesRemainIndependent()
    {
        var throttle = new PerSourceLogThrottle();

        Assert.True(throttle.ShouldLog("walking", 10f, 1f));
        Assert.False(throttle.ShouldLog("walking", 10.99f, 1f));
        Assert.True(throttle.ShouldLog("tractor", 10.25f, 1f));
        Assert.True(throttle.ShouldLog("walking", 11f, 1f));
    }

    [Fact]
    public void ClockResetAndExplicitResetAllowTheNextMessage()
    {
        var throttle = new PerSourceLogThrottle();
        Assert.True(throttle.ShouldLog("walking", 20f, 1f));

        Assert.True(throttle.ShouldLog("walking", 1f, 1f));
        Assert.False(throttle.ShouldLog("walking", 1.5f, 1f));

        throttle.Reset();
        Assert.True(throttle.ShouldLog("walking", 1.5f, 1f));
    }
}

public sealed class RuntimeOwnerLeaseTests
{
    [Fact]
    public void LeaseRejectsDuplicateOwnersAndNonOwnerCleanupIsANoOp()
    {
        var lease = new RuntimeOwnerLease<object, FakeComponent>();
        var owner = new object();
        int cleanupCalls = 0;

        Assert.True(lease.TryAcquire(owner));
        Assert.False(lease.TryAcquire(owner));
        Assert.False(lease.TryAcquire(new object()));
        Assert.False(lease.TryCleanupAndRelease(
            new object(),
            _ =>
            {
                cleanupCalls++;
                return true;
            }));
        Assert.Equal(0, cleanupCalls);
    }

    [Fact]
    public void AwakeRegisteredComponentSurvivesAFactoryExceptionForExactCleanup()
    {
        var lease = new RuntimeOwnerLease<object, FakeComponent>();
        var owner = new object();
        var awakeComponent = new FakeComponent(nativeId: 7);
        Assert.True(lease.TryAcquire(owner));
        Assert.True(lease.TryBeginComponentCreation(owner));
        Assert.True(lease.TryRegisterCreatingComponent(awakeComponent));
        lease.EndComponentCreation(owner);

        FakeComponent? cleaned = null;
        Assert.True(lease.TryCleanupAndRelease(
            owner,
            component =>
            {
                cleaned = component;
                return true;
            }));
        Assert.Same(awakeComponent, cleaned);
        Assert.True(lease.TryAcquire(new object()));
    }

    [Fact]
    public void EquivalentFactoryWrapperKeepsTheAwakeRegisteredComponent()
    {
        var lease = new RuntimeOwnerLease<object, FakeComponent>();
        var owner = new object();
        var awakeComponent = new FakeComponent(nativeId: 7);
        var returnedWrapper = new FakeComponent(nativeId: 7);
        Assert.True(lease.TryAcquire(owner));
        Assert.True(lease.TryBeginComponentCreation(owner));
        Assert.True(lease.TryRegisterCreatingComponent(awakeComponent));
        lease.EndComponentCreation(owner);

        Assert.True(lease.TryConfirmComponent(
            owner,
            returnedWrapper,
            out FakeComponent ownedComponent,
            static (registered, returned) => registered.NativeId == returned.NativeId));
        Assert.Same(awakeComponent, ownedComponent);
    }

    [Fact]
    public void FactoryReturnWithoutAwakeRegistrationCannotBeConfirmed()
    {
        var lease = new RuntimeOwnerLease<object, FakeComponent>();
        var owner = new object();
        var returnedComponent = new FakeComponent(nativeId: 7);
        Assert.True(lease.TryAcquire(owner));
        Assert.True(lease.TryBeginComponentCreation(owner));
        lease.EndComponentCreation(owner);

        Assert.False(lease.TryConfirmComponent(
            owner,
            returnedComponent,
            out _,
            static (registered, returned) => registered.NativeId == returned.NativeId));

        FakeComponent? cleaned = returnedComponent;
        Assert.True(lease.TryCleanupAndRelease(
            owner,
            component =>
            {
                cleaned = component;
                return true;
            }));
        Assert.Null(cleaned);
    }

    [Fact]
    public void FailedCleanupRetainsTheOwnerAndExactComponentForRetry()
    {
        var lease = new RuntimeOwnerLease<object, FakeComponent>();
        var owner = new object();
        var component = new FakeComponent(nativeId: 9);
        Assert.True(lease.TryAcquire(owner));
        Assert.True(lease.TryBeginComponentCreation(owner));
        Assert.True(lease.TryRegisterCreatingComponent(component));
        lease.EndComponentCreation(owner);

        Assert.False(lease.TryCleanupAndRelease(owner, value => value != component));
        Assert.False(lease.TryAcquire(new object()));

        Assert.False(lease.TryCleanupAndRelease(
            owner,
            _ => throw new InvalidOperationException("cleanup failed")));
        Assert.False(lease.TryAcquire(new object()));

        FakeComponent? retried = null;
        Assert.True(lease.TryCleanupAndRelease(
            owner,
            value =>
            {
                retried = value;
                return true;
            }));
        Assert.Same(component, retried);
        Assert.True(lease.TryAcquire(new object()));
    }

    [Fact]
    public void CompatibilityFailureRunsCleanupWithoutAComponentBeforeRelease()
    {
        var lease = new RuntimeOwnerLease<object, FakeComponent>();
        var owner = new object();
        bool cleanupCalled = false;
        Assert.True(lease.TryAcquire(owner));

        Assert.True(lease.TryCleanupAndRelease(
            owner,
            component =>
            {
                cleanupCalled = true;
                Assert.Null(component);
                return true;
            }));
        Assert.True(cleanupCalled);
        Assert.True(lease.TryAcquire(new object()));
    }

    [Fact]
    public void UnexpectedComponentCannotRegisterOutsideTheCreationWindow()
    {
        var lease = new RuntimeOwnerLease<object, FakeComponent>();
        Assert.False(lease.TryRegisterCreatingComponent(new FakeComponent(nativeId: 1)));

        var owner = new object();
        Assert.True(lease.TryAcquire(owner));
        Assert.False(lease.TryRegisterCreatingComponent(new FakeComponent(nativeId: 2)));
    }

    private sealed class FakeComponent
    {
        internal FakeComponent(int nativeId)
        {
            NativeId = nativeId;
        }

        internal int NativeId { get; }
    }
}

public sealed class RuntimeFeaturePolicyTests
{
    [Fact]
    public void WorkThrottleOwnerRespondsToEveryRuntimeInput()
    {
        Assert.True(RuntimeFeaturePolicy.ShouldOwnWorkThrottle(true, true, false));
        Assert.False(RuntimeFeaturePolicy.ShouldOwnWorkThrottle(false, true, false));
        Assert.False(RuntimeFeaturePolicy.ShouldOwnWorkThrottle(true, false, false));
        Assert.False(RuntimeFeaturePolicy.ShouldOwnWorkThrottle(true, true, true));
    }

    [Fact]
    public void NativePatchPoliciesHonorMasterAndRespectSwitches()
    {
        Assert.True(RuntimeFeaturePolicy.ShouldApplyAutoNativeClamp(true, true, false));
        Assert.False(RuntimeFeaturePolicy.ShouldApplyAutoNativeClamp(false, true, false));
        Assert.False(RuntimeFeaturePolicy.ShouldApplyAutoNativeClamp(true, false, false));
        Assert.False(RuntimeFeaturePolicy.ShouldApplyAutoNativeClamp(true, true, true));

        Assert.True(RuntimeFeaturePolicy.ShouldApplyMovementNativeCap(true, false, 12f, 7.7f));
        Assert.False(RuntimeFeaturePolicy.ShouldApplyMovementNativeCap(false, false, 12f, 7.7f));
        Assert.False(RuntimeFeaturePolicy.ShouldApplyMovementNativeCap(true, true, 12f, 7.7f));
        Assert.False(RuntimeFeaturePolicy.ShouldApplyMovementNativeCap(true, false, 7.7f, 7.7f));
    }

    [Fact]
    public void ExperimentalPoliciesChangeImmediatelyWithTheirSwitches()
    {
        Assert.True(RuntimeFeaturePolicy.ShouldUseAutoFieldFallback(true, true, false));
        Assert.False(RuntimeFeaturePolicy.ShouldUseAutoFieldFallback(true, false, false));
        Assert.False(RuntimeFeaturePolicy.ShouldUseAutoFieldFallback(true, true, true));

        Assert.True(RuntimeFeaturePolicy.ShouldApplyAutoPhysicalBoost(true, true, true));
        Assert.False(RuntimeFeaturePolicy.ShouldApplyAutoPhysicalBoost(true, true, false));
        Assert.False(RuntimeFeaturePolicy.ShouldApplyAutoPhysicalBoost(true, false, true));

        Assert.True(RuntimeFeaturePolicy.ShouldApplyAutoStopBoost(true, true, false));
        Assert.False(RuntimeFeaturePolicy.ShouldApplyAutoStopBoost(true, false, false));
        Assert.False(RuntimeFeaturePolicy.ShouldApplyAutoStopBoost(true, true, true));
    }
}

public sealed class SharedOwnerTransactionTests
{
    [Fact]
    public void NonOwnerReleaseIsANoOpAndDoesNotWriteSharedState()
    {
        var owners = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["other"] = true
        };
        int writes = 0;

        bool result = SharedOwnerTransaction.TrySetOwner(
            owners,
            "qol",
            want: false,
            forceWriteWhenUnchanged: false,
            _ => writes++,
            out bool sharedWant,
            out bool writeAttempted,
            out _,
            out string failure);

        Assert.True(result, failure);
        Assert.True(sharedWant);
        Assert.False(writeAttempted);
        Assert.Equal(0, writes);
        Assert.Equal(new[] { "other" }, owners.Keys);
    }

    [Fact]
    public void RepeatedReleaseWritesOnlyForTheOwnedTransition()
    {
        var owners = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["qol"] = true
        };
        var writes = new List<bool>();

        Assert.True(SharedOwnerTransaction.TrySetOwner(
            owners, "qol", false, false, writes.Add,
            out bool firstWant, out bool firstWrite, out _, out string firstFailure),
            firstFailure);
        Assert.True(SharedOwnerTransaction.TrySetOwner(
            owners, "qol", false, false, writes.Add,
            out bool secondWant, out bool secondWrite, out _, out string secondFailure),
            secondFailure);

        Assert.False(firstWant);
        Assert.True(firstWrite);
        Assert.False(secondWant);
        Assert.False(secondWrite);
        Assert.Equal(new[] { false }, writes);
        Assert.Empty(owners);
    }

    [Fact]
    public void AcquireSetterFailureRestoresMembershipAndSharedState()
    {
        var owners = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool sharedState = false;
        int calls = 0;

        bool result = SharedOwnerTransaction.TrySetOwner(
            owners,
            "qol",
            true,
            forceWriteWhenUnchanged: false,
            value =>
            {
                sharedState = value;
                if (++calls == 1)
                    throw new InvalidOperationException("injected acquire failure");
            },
            out bool sharedWant,
            out bool writeAttempted,
            out _,
            out _);

        Assert.False(result);
        Assert.True(writeAttempted);
        Assert.False(sharedWant);
        Assert.False(sharedState);
        Assert.Equal(2, calls);
        Assert.Empty(owners);
    }

    [Fact]
    public void ReleaseSetterFailureRestoresMembershipAndSharedState()
    {
        var owners = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["qol"] = true
        };
        bool sharedState = true;
        int calls = 0;

        bool result = SharedOwnerTransaction.TrySetOwner(
            owners,
            "qol",
            false,
            forceWriteWhenUnchanged: false,
            value =>
            {
                sharedState = value;
                if (++calls == 1)
                    throw new InvalidOperationException("injected release failure");
            },
            out bool sharedWant,
            out bool writeAttempted,
            out _,
            out _);

        Assert.False(result);
        Assert.True(writeAttempted);
        Assert.True(sharedWant);
        Assert.True(sharedState);
        Assert.Equal(2, calls);
        Assert.True(owners.ContainsKey("qol"));
    }

    [Fact]
    public void CoordinatorRetriesAnUncertainRollbackBeforeNonOwnerCleanupCompletes()
    {
        var owners = new Dictionary<string, bool>(StringComparer.Ordinal);
        var coordinator = new SharedOwnerCoordinator();
        bool sharedState = false;
        int calls = 0;

        bool failed = coordinator.TrySetOwner(
            owners,
            "qol",
            true,
            value =>
            {
                calls++;
                if (calls == 1)
                {
                    sharedState = value;
                    throw new InvalidOperationException("injected primary write failure");
                }
                if (calls == 2)
                    throw new InvalidOperationException("injected rollback write failure");
                sharedState = value;
            },
            out bool failedWant,
            out bool failedWrite,
            out _);

        Assert.False(failed);
        Assert.True(failedWrite);
        Assert.False(failedWant);
        Assert.True(sharedState);
        Assert.True(coordinator.RecoveryPending);
        Assert.Empty(owners);

        bool recovered = coordinator.TrySetOwner(
            owners,
            "qol",
            false,
            value => sharedState = value,
            out bool recoveredWant,
            out bool recoveryWrite,
            out string recoveryFailure);

        Assert.True(recovered, recoveryFailure);
        Assert.False(recoveredWant);
        Assert.True(recoveryWrite);
        Assert.False(sharedState);
        Assert.False(coordinator.RecoveryPending);
        Assert.Empty(owners);
    }
}

public sealed class StableFloatPairTrackerTests
{
    [Fact]
    public void PartialPairDriftReusesOnlyTheStillOwnedStableBase()
    {
        var tracker = new StableFloatPairTracker<int>();
        tracker.CommitBoost(7, new FloatPair(2f, 3f), new FloatPair(8f, 12f));

        FloatPairPlan plan = tracker.PlanBoost(7, new FloatPair(4f, 12f));

        Assert.Equal(4f, plan.StableBase.First);
        Assert.Equal(3f, plan.StableBase.Second);
        Assert.Equal(16f, plan.StableBase.First * 4f);
        Assert.Equal(12f, plan.StableBase.Second * 4f);
    }

    [Fact]
    public void UnchangedWrittenPairNeverBecomesItsOwnBase()
    {
        var tracker = new StableFloatPairTracker<int>();
        tracker.CommitBoost(7, new FloatPair(2f, 3f), new FloatPair(8f, 12f));

        FloatPairPlan plan = tracker.PlanBoost(7, new FloatPair(8f, 12f));

        Assert.Equal(2f, plan.StableBase.First);
        Assert.Equal(3f, plan.StableBase.Second);
    }

    [Fact]
    public void RestorePreservesExternalDriftAndRestoresStillOwnedMember()
    {
        var tracker = new StableFloatPairTracker<int>();
        tracker.CommitBoost(7, new FloatPair(2f, 3f), new FloatPair(8f, 12f));

        Assert.True(tracker.TryPlanRestore(7, new FloatPair(5f, 12f), out FloatPair restore));
        Assert.Equal(5f, restore.First);
        Assert.Equal(3f, restore.Second);

        tracker.CommitRestore(7);
        Assert.False(tracker.Contains(7));
    }
}

public sealed class FloatPairTransactionTests
{
    [Fact]
    public void SecondWriteFailureRestoresFirstValue()
    {
        float first = 2f;
        float second = 3f;
        int secondCalls = 0;

        FloatPairTransactionResult result = FloatPairTransaction.TryWrite(
            new FloatPair(first, second),
            new FloatPair(8f, 12f),
            value => first = value,
            value =>
            {
                secondCalls++;
                if (secondCalls == 1)
                    throw new InvalidOperationException("second write failed");
                second = value;
            });

        Assert.False(result.Success);
        Assert.True(result.RollbackSucceeded);
        Assert.Equal(2f, first);
        Assert.Equal(3f, second);
        Assert.Equal(2, secondCalls);
    }

    [Fact]
    public void RollbackFailureLocksPairUntilCleanupSucceeds()
    {
        var tracker = new StableFloatPairTracker<int>();
        float first = 2f;
        float second = 3f;
        bool failSecondWrite = true;
        bool failFirstRollback = true;
        var stable = new FloatPair(first, second);
        var attempted = new FloatPair(8f, 12f);

        FloatPairTransactionResult failed = FloatPairTransaction.TryWrite(
            stable,
            attempted,
            value =>
            {
                if (value == stable.First && failFirstRollback)
                    throw new InvalidOperationException("first rollback failed");
                first = value;
            },
            value =>
            {
                if (failSecondWrite)
                {
                    failSecondWrite = false;
                    throw new InvalidOperationException("second write failed");
                }
                second = value;
            });
        Assert.False(failed.RollbackSucceeded);
        tracker.MarkUncertain(7, stable, attempted);
        Assert.True(tracker.IsUncertain(7));

        Assert.True(tracker.TryPlanRestore(7, new FloatPair(first, second), out FloatPair restore));
        failFirstRollback = false;
        FloatPairTransactionResult recovered = FloatPairTransaction.TryWrite(
            new FloatPair(first, second),
            restore,
            value => first = value,
            value => second = value);
        Assert.True(recovered.Success);
        tracker.CommitRestore(7);
        Assert.False(tracker.Contains(7));
        Assert.Equal(2f, first);
        Assert.Equal(3f, second);
    }
}

public sealed class NativeFloatPatchSetTests
{
    private static readonly NativeFloatPatchTarget Speed = new(4, 3.125f, "speed");
    private static readonly NativeFloatPatchTarget Interval = new(8, 0.176f, "interval");

    [Fact]
    public void DisabledColdStartDoesNotTouchNativeMemory()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);

        NativeFloatPatchSetResult result = patches.Reconcile(enabled: false);

        Assert.True(result.Success);
        Assert.False(result.Active);
        Assert.Empty(memory.Operations);
    }

    [Fact]
    public void PreexistingDesiredValuesArePreservedWithoutClaimingOwnership()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 7.7f), (8, 0.02f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);

        NativeFloatPatchSetResult enabled = patches.Reconcile(true, 7.7f, 0.02f);
        NativeFloatPatchSetResult disabled = patches.Reconcile(false);

        Assert.False(enabled.Success);
        Assert.True(enabled.Active);
        Assert.False(disabled.Success);
        Assert.True(disabled.Active);
        Assert.False(patches.HasCleanupObligation);
        Assert.Equal(7.7f, memory.ValueAt(4));
        Assert.Equal(0.02f, memory.ValueAt(8));
        Assert.Empty(memory.WriteOperations);
    }

    [Fact]
    public void DisableRestoresExactOriginalsAndReenableInstallsAgain()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);

        NativeFloatPatchSetResult first = patches.Reconcile(true, 7.7f, 0.02f);
        Assert.True(first.Success);
        Assert.True(first.Active);
        Assert.Equal(7.7f, memory.ValueAt(4));
        Assert.Equal(0.02f, memory.ValueAt(8));

        NativeFloatPatchSetResult disabled = patches.Reconcile(false);
        Assert.True(disabled.Success);
        Assert.False(disabled.Active);
        Assert.Equal(3.125f, memory.ValueAt(4));
        Assert.Equal(0.176f, memory.ValueAt(8));

        NativeFloatPatchSetResult second = patches.Reconcile(true, 8.5f, 0.01f);
        Assert.True(second.Success);
        Assert.True(second.Active);
        Assert.Equal(8.5f, memory.ValueAt(4));
        Assert.Equal(0.01f, memory.ValueAt(8));
    }

    [Fact]
    public void RuntimeValueChangeReplacesOwnedPairWithoutUsingItAsOriginal()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);
        Assert.True(patches.Reconcile(true, 7.7f, 0.02f).Success);

        NativeFloatPatchSetResult changed = patches.Reconcile(true, 9f, 0.005f);

        Assert.True(changed.Success);
        Assert.True(changed.Active);
        Assert.Equal(9f, memory.ValueAt(4));
        Assert.Equal(0.005f, memory.ValueAt(8));
    }

    [Fact]
    public void PartialNativeDriftRestoresOwnedRemainderAndBlocksFallback()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);
        Assert.True(patches.Reconcile(true, 7.7f, 0.02f).Success);
        memory.SetExternal(8, 0.123f);

        NativeFloatPatchSetResult result = patches.Reconcile(true, 8.5f, 0.01f);

        Assert.False(result.Success);
        Assert.True(result.Active);
        Assert.False(result.Uncertain);
        Assert.False(patches.HasCleanupObligation);
        Assert.Equal(3.125f, memory.ValueAt(4));
        Assert.Equal(0.123f, memory.ValueAt(8));
    }

    [Fact]
    public void ColdUnexpectedExternalValueBlocksFallbackWithoutCleanupOwnership()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 9f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);

        NativeFloatPatchSetResult result = patches.Reconcile(true, 7.7f, 0.02f);

        Assert.False(result.Success);
        Assert.True(result.Active);
        Assert.False(result.Uncertain);
        Assert.False(patches.HasCleanupObligation);
        Assert.Equal(9f, memory.ValueAt(4));
        Assert.Equal(0.176f, memory.ValueAt(8));
        Assert.Empty(memory.WriteOperations);
    }

    [Fact]
    public void FallbackInspectionBlocksExternalValuesWithoutWritingThem()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 9f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);

        NativeFloatPatchSetResult blocked = patches.InspectForExternalValues();
        memory.SetExternal(4, 3.125f);
        NativeFloatPatchSetResult safe = patches.InspectForExternalValues();

        Assert.False(blocked.Success);
        Assert.True(blocked.Active);
        Assert.False(blocked.Uncertain);
        Assert.True(safe.Success);
        Assert.False(safe.Active);
        Assert.False(patches.HasCleanupObligation);
        Assert.Empty(memory.WriteOperations);
    }

    [Fact]
    public void ExternalBlockerReturningToOriginalAllowsACompleteApply()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 9f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);
        Assert.True(patches.Reconcile(true, 7.7f, 0.02f).Active);
        memory.SetExternal(4, 3.125f);

        NativeFloatPatchSetResult recovered = patches.Reconcile(true, 7.7f, 0.02f);

        Assert.True(recovered.Success);
        Assert.True(recovered.Active);
        Assert.True(patches.HasCleanupObligation);
        Assert.Equal(7.7f, memory.ValueAt(4));
        Assert.Equal(0.02f, memory.ValueAt(8));
    }

    [Fact]
    public void ReadFailureWhileAppliedKeepsManagedFallbackBlocked()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);
        Assert.True(patches.Reconcile(true, 7.7f, 0.02f).Success);
        memory.FailNextReadRva = 8;

        NativeFloatPatchSetResult result = patches.Reconcile(true, 8.5f, 0.01f);

        Assert.False(result.Success);
        Assert.True(result.Active);
        Assert.Equal(7.7f, memory.ValueAt(4));
        Assert.Equal(0.02f, memory.ValueAt(8));
    }

    [Fact]
    public void ColdReadFailureKeepsManagedFallbackBlockedWithoutClaimingCleanup()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f))
        {
            FailNextReadRva = 4
        };
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);

        NativeFloatPatchSetResult result = patches.Reconcile(true, 7.7f, 0.02f);

        Assert.False(result.Success);
        Assert.True(result.Active);
        Assert.True(result.Uncertain);
        Assert.False(patches.HasCleanupObligation);
        Assert.Empty(memory.WriteOperations);
        Assert.Equal(3.125f, memory.ValueAt(4));
        Assert.Equal(0.176f, memory.ValueAt(8));
    }

    [Fact]
    public void SecondAddressFailureRollsBackFirstAddress()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f))
        {
            FailNextWriteRva = 8
        };
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);

        NativeFloatPatchSetResult result = patches.Reconcile(true, 7.7f, 0.02f);

        Assert.False(result.Success);
        Assert.False(result.Active);
        Assert.Equal(3.125f, memory.ValueAt(4));
        Assert.Equal(0.176f, memory.ValueAt(8));
        Assert.Equal(
            new[] { "write:4:7.7", "write:8:0.02:failed", "write:8:0.176", "write:4:3.125" },
            memory.WriteOperations);
    }

    [Fact]
    public void RestoreFailureRollsBackToTheFullyAppliedPair()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);
        Assert.True(patches.Reconcile(true, 7.7f, 0.02f).Success);
        memory.FailAfterWriteRva = 8;

        NativeFloatPatchSetResult result = patches.Reconcile(false);

        Assert.False(result.Success);
        Assert.True(result.Active);
        Assert.Equal(7.7f, memory.ValueAt(4));
        Assert.Equal(0.02f, memory.ValueAt(8));
        Assert.Equal(
            new[] { "write:4:3.125", "write:8:0.176:failed-after-write", "write:8:0.02", "write:4:7.7" },
            memory.WriteOperationsAfter(2));
    }

    [Fact]
    public void RestoreRollbackFailureCanBeCleanedUpOnRetry()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);
        Assert.True(patches.Reconcile(true, 7.7f, 0.02f).Success);
        memory.FailNextWriteRva = 8;
        memory.FailNextWriteValueRva = 4;
        memory.FailNextWriteValue = 7.7f;

        NativeFloatPatchSetResult failed = patches.Reconcile(false);

        Assert.False(failed.Success);
        Assert.True(failed.Active);
        Assert.True(failed.Uncertain);
        Assert.True(patches.HasCleanupObligation);
        Assert.Equal(3.125f, memory.ValueAt(4));
        Assert.Equal(0.02f, memory.ValueAt(8));

        NativeFloatPatchSetResult recovered = patches.Reconcile(false);

        Assert.True(recovered.Success);
        Assert.False(recovered.Active);
        Assert.False(recovered.Uncertain);
        Assert.False(patches.HasCleanupObligation);
        Assert.Equal(3.125f, memory.ValueAt(4));
        Assert.Equal(0.176f, memory.ValueAt(8));
    }

    [Fact]
    public void RollbackFailureKeepsFallbackBlockedUntilAReconcileProvesThePair()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f))
        {
            FailNextWriteRva = 8,
            FailOriginalWriteRva = 4
        };
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);

        NativeFloatPatchSetResult failed = patches.Reconcile(true, 7.7f, 0.02f);

        Assert.False(failed.Success);
        Assert.True(failed.Active);
        Assert.Equal(7.7f, memory.ValueAt(4));
        Assert.Equal(0.176f, memory.ValueAt(8));
        Assert.True(patches.Reconcile(false).Active);

        memory.FailOriginalWriteRva = null;
        NativeFloatPatchSetResult recovered = patches.Reconcile(true, 7.7f, 0.02f);
        Assert.True(recovered.Success);
        Assert.True(recovered.Active);
        Assert.True(patches.Reconcile(false).Success);
        Assert.Equal(3.125f, memory.ValueAt(4));
        Assert.Equal(0.176f, memory.ValueAt(8));
    }

    [Fact]
    public void PersistentProtectionRestoreFailureBlocksFallbackAndCanBeRetried()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f))
        {
            FailProtectionRestoreRva = 8,
            ProtectionRecoveryFailuresRemaining = int.MaxValue
        };
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);

        NativeFloatPatchSetResult failed = patches.Reconcile(true, 7.7f, 0.02f);

        Assert.False(failed.Success);
        Assert.True(failed.Active);
        Assert.True(failed.Uncertain);
        Assert.True(patches.HasCleanupObligation);

        memory.ProtectionRecoveryFailuresRemaining = 0;
        NativeFloatPatchSetResult recovered = patches.Reconcile(false);
        Assert.True(recovered.Success);
        Assert.False(recovered.Active);
        Assert.False(recovered.Uncertain);
        Assert.False(patches.HasCleanupObligation);
        Assert.Equal(3.125f, memory.ValueAt(4));
        Assert.Equal(0.176f, memory.ValueAt(8));
    }

    [Fact]
    public void SharedProtectionFailureDoesNotPoisonAnUntouchedPatchSet()
    {
        var memory = new FakeNativeFloatMemory(20, (4, 3.125f), (8, 0.176f), (12, 7.7f))
        {
            FailProtectionRestoreRva = 8,
            ProtectionRecoveryFailuresRemaining = int.MaxValue
        };
        var autoPatches = new NativeFloatPatchSet(memory, Speed, Interval);
        var movementPatches = new NativeFloatPatchSet(
            memory,
            new NativeFloatPatchTarget(12, 7.7f, "movement"));

        NativeFloatPatchSetResult autoFailure = autoPatches.Reconcile(true, 7.7f, 0.02f);
        NativeFloatPatchSetResult transientMovementBlock = movementPatches.Reconcile(true, 12f);

        Assert.False(autoFailure.Success);
        Assert.True(autoFailure.Uncertain);
        Assert.False(transientMovementBlock.Success);
        Assert.True(transientMovementBlock.Active);
        Assert.True(transientMovementBlock.Uncertain);
        Assert.True(movementPatches.HasCleanupObligation);

        memory.ProtectionRecoveryFailuresRemaining = 0;
        NativeFloatPatchSetResult autoCleanup = autoPatches.Reconcile(false);
        NativeFloatPatchSetResult movementCleanup = movementPatches.Reconcile(false);
        NativeFloatPatchSetResult repeatedMovementCleanup = movementPatches.Reconcile(false);

        Assert.True(autoCleanup.Success);
        Assert.False(autoCleanup.Active);
        Assert.True(movementCleanup.Success);
        Assert.False(movementCleanup.Active);
        Assert.True(repeatedMovementCleanup.Success);
        Assert.False(repeatedMovementCleanup.Active);
        Assert.False(movementPatches.HasCleanupObligation);
        Assert.Equal(7.7f, memory.ValueAt(12));
    }

    [Fact]
    public void BoundsAreCheckedForEveryRvaBeforeAnyReadOrWrite()
    {
        var memory = new FakeNativeFloatMemory(10, (4, 3.125f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);

        NativeFloatPatchSetResult result = patches.Reconcile(true, 7.7f, 0.02f);

        Assert.False(result.Success);
        Assert.True(result.Active);
        Assert.True(result.Uncertain);
        Assert.False(patches.HasCleanupObligation);
        Assert.Equal(new[] { "bounds:4:4", "bounds:8:4" }, memory.Operations);
        Assert.Empty(memory.WriteOperations);
    }

    [Fact]
    public void DisableRestoresOwnedAddressButPreservesExternalDrift()
    {
        var memory = new FakeNativeFloatMemory(16, (4, 3.125f), (8, 0.176f));
        var patches = new NativeFloatPatchSet(memory, Speed, Interval);
        Assert.True(patches.Reconcile(true, 7.7f, 0.02f).Success);
        memory.SetExternal(8, 0.123f);

        NativeFloatPatchSetResult result = patches.Reconcile(false);

        Assert.False(result.Success);
        Assert.True(result.Active);
        Assert.False(result.Uncertain);
        Assert.False(patches.HasCleanupObligation);
        Assert.Equal(3.125f, memory.ValueAt(4));
        Assert.Equal(0.123f, memory.ValueAt(8));
    }

    private sealed class FakeNativeFloatMemory : INativeFloatMemory
    {
        private readonly int _moduleSize;
        private readonly Dictionary<int, float> _values = new();
        private readonly Dictionary<int, float> _originalValues = new();

        internal FakeNativeFloatMemory(int moduleSize, params (int Rva, float Value)[] values)
        {
            _moduleSize = moduleSize;
            foreach ((int rva, float value) in values)
            {
                _values[rva] = value;
                _originalValues[rva] = value;
            }
        }

        internal List<string> Operations { get; } = new();
        internal IEnumerable<string> WriteOperations => Operations.FindAll(value => value.StartsWith("write:", StringComparison.Ordinal));
        internal int? FailNextWriteRva { get; set; }
        internal int? FailNextWriteValueRva { get; set; }
        internal float? FailNextWriteValue { get; set; }
        internal int? FailAfterWriteRva { get; set; }
        internal int? FailNextReadRva { get; set; }
        internal int? FailOriginalWriteRva { get; set; }
        internal int? FailProtectionRestoreRva { get; set; }
        internal int ProtectionRecoveryFailuresRemaining { get; set; }
        public bool ProtectionUncertain { get; private set; }

        public bool TryRecoverProtection(out string failure)
        {
            Operations.Add("protection:recover");
            if (!ProtectionUncertain)
            {
                failure = string.Empty;
                return true;
            }

            if (ProtectionRecoveryFailuresRemaining > 0)
            {
                if (ProtectionRecoveryFailuresRemaining != int.MaxValue)
                    ProtectionRecoveryFailuresRemaining--;
                failure = "injected persistent protection failure";
                return false;
            }

            ProtectionUncertain = false;
            failure = string.Empty;
            return true;
        }

        public bool IsRangeValid(int rva, int byteCount)
        {
            Operations.Add($"bounds:{rva}:{byteCount}");
            return rva >= 0 && byteCount >= 0 && (long)rva + byteCount <= _moduleSize;
        }

        public float Read(int rva)
        {
            if (FailNextReadRva == rva)
            {
                FailNextReadRva = null;
                Operations.Add($"read:{rva}:failed");
                throw new InvalidOperationException("injected read failure");
            }

            Operations.Add($"read:{rva}");
            return _values[rva];
        }

        public void Write(int rva, float value)
        {
            if (ProtectionUncertain && !TryRecoverProtection(out string recoveryFailure))
                throw new InvalidOperationException(recoveryFailure);

            if (FailNextWriteRva == rva)
            {
                FailNextWriteRva = null;
                Operations.Add($"write:{rva}:{value}:failed");
                throw new InvalidOperationException("injected write failure");
            }

            if (FailAfterWriteRva == rva)
            {
                FailAfterWriteRva = null;
                _values[rva] = value;
                Operations.Add($"write:{rva}:{value}:failed-after-write");
                throw new InvalidOperationException("injected post-write failure");
            }

            if (FailNextWriteValueRva == rva &&
                FailNextWriteValue.HasValue &&
                value == FailNextWriteValue.Value)
            {
                FailNextWriteValueRva = null;
                FailNextWriteValue = null;
                Operations.Add($"write:{rva}:{value}:failed-value");
                throw new InvalidOperationException("injected value-specific write failure");
            }

            if (FailOriginalWriteRva == rva &&
                _originalValues.TryGetValue(rva, out float original) &&
                value == original)
            {
                Operations.Add($"write:{rva}:{value}:failed-original");
                throw new InvalidOperationException("injected rollback failure");
            }

            Operations.Add($"write:{rva}:{value}");
            _values[rva] = value;
            if (FailProtectionRestoreRva == rva)
            {
                FailProtectionRestoreRva = null;
                ProtectionUncertain = true;
                Operations.Add($"protection:{rva}:failed");
                throw new InvalidOperationException("injected protection restore failure");
            }
        }

        internal float ValueAt(int rva) => _values[rva];
        internal void SetExternal(int rva, float value) => _values[rva] = value;
        internal IEnumerable<string> WriteOperationsAfter(int skip)
        {
            List<string> operations = Operations.FindAll(value => value.StartsWith("write:", StringComparison.Ordinal));
            return operations.GetRange(skip, operations.Count - skip);
        }
    }
}
