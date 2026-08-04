using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MonoMod.Core;

namespace MonoMod.RuntimeDetour
{
    /// <summary>
    /// Defers <see cref="ILHook.Apply"/> calls and rebuilds each target's IL chain once.
    /// A target used before the final flush commits its own pending hooks first.
    /// </summary>
    public sealed class ILHookTransaction : IDisposable
    {
        private sealed class OrderContext
        {
            public readonly long Order;
            public readonly bool FlushImmediately;
            public long Sequence;
            public OrderContext(long order, bool flushImmediately)
            {
                Order = order;
                FlushImmediately = flushImmediately;
            }
        }

        private sealed class PendingTarget
        {
            public readonly DetourManager.ManagedDetourState State;
            public readonly IDetourFactory Factory;
            public readonly Action BeforeInvoke;
            public readonly long FirstSequence;
            public readonly List<(ILHook Hook, long Order, long Local, long Global)> Hooks = new();

            public PendingTarget(ILHookTransaction transaction, ILHook hook, long firstSequence)
            {
                State = hook.ManagedState;
                Factory = hook.HookState.Factory;
                FirstSequence = firstSequence;
                BeforeInvoke = () => transaction.CommitTarget(this);
            }
        }

        private sealed class OrderScope : IDisposable
        {
            private readonly OrderContext? previous;
            private int disposed;
            public OrderScope(OrderContext? previous) => this.previous = previous;
            /// <summary>Cancels hooks which have not been committed.</summary>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                    currentOrder.Value = previous;
            }
        }

        private static readonly object sync = new();
        private static readonly AsyncLocal<OrderContext?> currentOrder = new();
        private static readonly Dictionary<ILHook, ILHookTransaction> pendingOwners = new();
        private static ILHookTransaction? activeTransaction;

        private readonly object commitGate = new();
        private readonly Dictionary<DetourManager.ManagedDetourState, PendingTarget> targets = new();
        private long globalSequence;
        private int pendingCount;
        private int state;

        private ILHookTransaction() { }

        /// <summary>Starts the process-wide IL-hook transaction.</summary>
        public static ILHookTransaction Begin()
        {
            lock (sync)
            {
                if (activeTransaction is not null)
                    throw new InvalidOperationException("An ILHook transaction is already active");
                return activeTransaction = new ILHookTransaction();
            }
        }

        /// <summary>
        /// Assigns a stable order to hooks queued in the current execution context.
        /// When <paramref name="flushImmediately"/> is set, each affected target is
        /// committed before <see cref="ILHook.Apply"/> returns.
        /// </summary>
        public static IDisposable EnterOrder(long order, bool flushImmediately = false)
        {
            var previous = currentOrder.Value;
            currentOrder.Value = new OrderContext(order, flushImmediately);
            return new OrderScope(previous);
        }

        /// <summary>Gets the number of hooks which have not been committed.</summary>
        public int PendingCount
        {
            get { lock (sync) return pendingCount; }
        }

        internal static bool TryQueue(ILHook hook, out Action? afterApply)
        {
            afterApply = null;
            lock (sync)
            {
                var active = activeTransaction;
                if (active is null || active.state != 0)
                    return false;
                if (pendingOwners.ContainsKey(hook))
                    return true;

                var order = currentOrder.Value;
                var global = ++active.globalSequence;
                if (!active.targets.TryGetValue(hook.ManagedState, out var target))
                {
                    target = new PendingTarget(active, hook, global);
                    active.targets.Add(hook.ManagedState, target);
                }

                target.Hooks.Add((hook, order?.Order ?? long.MaxValue, order is null ? 0 : ++order.Sequence, global));
                pendingOwners.Add(hook, active);
                active.pendingCount++;
                hook.SetTransactionPending(true);
                try
                {
                    hook.ManagedState.ActivateILHookTransactionGate(target.BeforeInvoke, target.Factory);
                }
                catch
                {
                    active.RemovePending(target, hook, deactivateEmptyTarget: true);
                    throw;
                }

                if (order?.FlushImmediately == true)
                    afterApply = target.BeforeInvoke;
                return true;
            }
        }

        internal static bool TryCancel(ILHook hook)
        {
            lock (sync)
            {
                if (!pendingOwners.TryGetValue(hook, out var transaction)
                    || !transaction.targets.TryGetValue(hook.ManagedState, out var target))
                    return false;
                transaction.RemovePending(target, hook, deactivateEmptyTarget: true);
                return true;
            }
        }

        /// <summary>Commits pending hooks, rebuilding each target method at most once.</summary>
        public (int Hooks, int Targets) Flush()
        {
            PendingTarget[] snapshot;
            lock (sync)
            {
                if (!ReferenceEquals(activeTransaction, this) || state != 0)
                    throw new InvalidOperationException("The ILHook transaction is not active");
                state = 1;
                activeTransaction = null;
                snapshot = targets.Values.OrderBy(target => target.FirstSequence).ToArray();
            }

            var hooks = 0;
            var committedTargets = 0;
            var completed = false;
            try
            {
                foreach (var target in snapshot)
                {
                    var committed = CommitTarget(target);
                    hooks += committed;
                    if (committed != 0)
                        committedTargets++;
                }
                lock (sync) state = 2;
                completed = true;
                return (hooks, committedTargets);
            }
            finally
            {
                if (!completed)
                {
                    lock (sync) state = 3;
                    CancelPendingTargets();
                }
            }
        }

        private int CommitTarget(PendingTarget target)
        {
            lock (commitGate)
                return CommitTargetLocked(target);
        }

        private int CommitTargetLocked(PendingTarget target)
        {
            List<ILHook> hooks;
            DetourManager.SingleILHookState[] hookStates;
            var lockTaken = false;
            try
            {
                target.State.detourLock.Enter(ref lockTaken);
                lock (sync)
                {
                    if (!targets.TryGetValue(target.State, out var current) || !ReferenceEquals(current, target))
                        return 0;
                    targets.Remove(target.State);
                    hooks = target.Hooks
                        .OrderBy(item => item.Order)
                        .ThenBy(item => item.Local)
                        .ThenBy(item => item.Global)
                        .Select(item => item.Hook)
                        .ToList();
                    target.Hooks.Clear();
                    pendingCount -= hooks.Count;
                    foreach (var hook in hooks)
                        pendingOwners.Remove(hook);
                    hookStates = hooks.Select(hook => hook.HookState).ToArray();
                }

                try
                {
                    target.State.AddILHooksBatch(hookStates, takeLock: false, invokeEvents: false);
                }
                finally
                {
                    foreach (var hook in hooks)
                        hook.SetTransactionPending(false);
                    target.State.DeactivateILHookTransactionGate(target.BeforeInvoke, target.Factory);
                }
            }
            finally
            {
                if (lockTaken)
                    target.State.detourLock.Exit(true);
            }

            target.State.InvokeILHooksApplied(hookStates);
            return hooks.Count;
        }

        private void RemovePending(PendingTarget target, ILHook hook, bool deactivateEmptyTarget)
        {
            var index = target.Hooks.FindIndex(item => ReferenceEquals(item.Hook, hook));
            if (index < 0)
                return;
            target.Hooks.RemoveAt(index);
            pendingOwners.Remove(hook);
            pendingCount--;
            hook.SetTransactionPending(false);
            if (deactivateEmptyTarget && target.Hooks.Count == 0)
            {
                targets.Remove(target.State);
                target.State.DeactivateILHookTransactionGate(target.BeforeInvoke, target.Factory);
            }
        }

        private void CancelPendingTargets()
        {
            PendingTarget[] snapshot;
            lock (sync) snapshot = targets.Values.ToArray();
            foreach (var target in snapshot)
            {
                var lockTaken = false;
                try
                {
                    target.State.detourLock.Enter(ref lockTaken);
                    lock (sync)
                    {
                        if (!targets.TryGetValue(target.State, out var current) || !ReferenceEquals(current, target))
                            continue;
                        targets.Remove(target.State);
                        pendingCount -= target.Hooks.Count;
                        foreach (var item in target.Hooks)
                        {
                            pendingOwners.Remove(item.Hook);
                            item.Hook.SetTransactionPending(false);
                        }
                        target.Hooks.Clear();
                    }
                    target.State.DeactivateILHookTransactionGate(target.BeforeInvoke, target.Factory);
                }
                finally
                {
                    if (lockTaken)
                        target.State.detourLock.Exit(true);
                }
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (sync)
            {
                if (state != 0)
                    return;
                state = 3;
                if (ReferenceEquals(activeTransaction, this))
                    activeTransaction = null;
            }
            CancelPendingTargets();
        }
    }
}
