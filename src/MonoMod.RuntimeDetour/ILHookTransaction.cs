using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MonoMod.Core;

namespace MonoMod.RuntimeDetour
{
    /// <summary>
    /// Defers a group of <see cref="ILHook.Apply"/> operations and commits all
    /// hooks targeting the same method with a single IL-chain rebuild.
    /// </summary>
    /// <remarks>
    /// This is intended for controlled startup phases where many independent
    /// components install hooks. If a target method runs before the transaction
    /// is flushed, that target's pending hooks are committed immediately before
    /// its body executes. Outside an active transaction, ILHook behavior is
    /// unchanged.
    /// </remarks>
    public sealed class ILHookTransaction : IDisposable
    {
        private sealed class OrderContext
        {
            public readonly long Order;
            public long Sequence;

            public OrderContext(long order)
            {
                Order = order;
            }
        }

        private sealed class PendingHook
        {
            public readonly ILHook Hook;
            public readonly long Order;
            public readonly long LocalSequence;
            public readonly long GlobalSequence;

            public PendingHook(ILHook hook, long order, long localSequence, long globalSequence)
            {
                Hook = hook;
                Order = order;
                LocalSequence = localSequence;
                GlobalSequence = globalSequence;
            }
        }

        private sealed class PendingTarget
        {
            public readonly DetourManager.ManagedDetourState State;
            public readonly IDetourFactory Factory;
            public readonly object Gate = new();
            public readonly Action BeforeInvoke;
            public readonly long FirstSequence;

            public PendingTarget(ILHookTransaction transaction, ILHook hook, long firstSequence)
            {
                State = hook.ManagedState;
                Factory = hook.HookState.Factory;
                FirstSequence = firstSequence;
                BeforeInvoke = () => transaction.FlushTarget(this);
            }
        }

        private sealed class Scope : IDisposable
        {
            private readonly OrderContext? previous;
            private int disposed;

            public Scope(OrderContext? previous)
            {
                this.previous = previous;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                    currentOrder.Value = previous;
            }
        }

        private sealed class MonitorScope : IDisposable
        {
            private object? gate;

            public MonitorScope(object gate)
            {
                this.gate = gate;
                Monitor.Enter(gate);
            }

            public void Dispose()
            {
                var value = Interlocked.Exchange(ref gate, null);
                if (value is not null)
                    Monitor.Exit(value);
            }
        }

        private static readonly object transactionLock = new();
        private static readonly AsyncLocal<OrderContext?> currentOrder = new();
        private static readonly ConcurrentDictionary<ILHook, ILHookTransaction> pendingOwners = new();
        private static ILHookTransaction? activeTransaction;

        private readonly ConcurrentDictionary<ILHook, PendingHook> pending = new();
        private readonly ConcurrentDictionary<DetourManager.ManagedDetourState, PendingTarget> targets = new();
        private readonly ConcurrentDictionary<object, object> ownerGates = new();
        private readonly object unknownOwnerGate = new();
        private long globalSequence;
        private int state;

        private ILHookTransaction()
        {
        }

        /// <summary>
        /// Starts the process-wide IL-hook transaction.
        /// </summary>
        public static ILHookTransaction Begin()
        {
            lock (transactionLock)
            {
                if (activeTransaction is not null)
                    throw new InvalidOperationException("An ILHook transaction is already active");

                var transaction = new ILHookTransaction();
                Volatile.Write(ref activeTransaction, transaction);
                return transaction;
            }
        }

        /// <summary>
        /// Associates subsequently queued hooks on the current execution context
        /// with a stable ordering key. Hooks with the same key preserve call order.
        /// </summary>
        public static IDisposable EnterOrder(long order)
        {
            var previous = currentOrder.Value;
            currentOrder.Value = new OrderContext(order);
            return new Scope(previous);
        }

        /// <summary>
        /// Gets the number of hooks which are still waiting to be committed.
        /// </summary>
        public int PendingCount => pending.Count;

        internal static bool TryQueue(ILHook hook)
        {
            lock (transactionLock)
            {
                var transaction = Volatile.Read(ref activeTransaction);
                if (transaction is null || Volatile.Read(ref transaction.state) != 0)
                    return false;

                var order = currentOrder.Value;
                var item = new PendingHook(
                    hook,
                    order?.Order ?? long.MaxValue,
                    order is null ? 0 : Interlocked.Increment(ref order.Sequence),
                    Interlocked.Increment(ref transaction.globalSequence)
                );

                if (!transaction.pending.TryAdd(hook, item))
                    return true;
                if (!pendingOwners.TryAdd(hook, transaction))
                {
                    transaction.pending.TryRemove(hook, out _);
                    return false;
                }

                hook.SetTransactionPending(true);
                var target = transaction.targets.GetOrAdd(hook.ManagedState,
                    _ => new PendingTarget(transaction, hook, item.GlobalSequence));
                try
                {
                    hook.ManagedState.ActivateILHookTransactionGate(target.BeforeInvoke, target.Factory);
                    return true;
                }
                catch
                {
                    transaction.pending.TryRemove(hook, out _);
                    pendingOwners.TryRemove(hook, out _);
                    hook.SetTransactionPending(false);
                    if (!transaction.HasPendingHooks(target.State))
                    {
                        target.State.DeactivateILHookTransactionGate(target.BeforeInvoke, target.Factory);
                        transaction.targets.TryRemove(target.State, out _);
                    }
                    throw;
                }
            }
        }

        internal static bool TryCancel(ILHook hook)
        {
            if (!pendingOwners.TryGetValue(hook, out var transaction))
                return false;
            if (!transaction.pending.TryRemove(hook, out _))
                return false;

            pendingOwners.TryRemove(hook, out _);
            hook.SetTransactionPending(false);
            if (!transaction.HasPendingHooks(hook.ManagedState)
                && transaction.targets.TryGetValue(hook.ManagedState, out var target))
            {
                target.State.DeactivateILHookTransactionGate(target.BeforeInvoke, target.Factory);
                transaction.targets.TryRemove(target.State, out _);
            }
            return true;
        }

        /// <summary>
        /// Commits every queued hook. Each target method is rebuilt only once.
        /// Target methods may be committed concurrently. Manipulators with the
        /// same owner key are always executed serially; different owners may run
        /// concurrently, while clone, generation and JIT work remain outside of
        /// the owner gate.
        /// </summary>
        /// <returns>The number of hooks and target methods committed.</returns>
        [CLSCompliant(false)]
        public (int Hooks, int Targets) Flush(int maxDegreeOfParallelism = 1,
            Func<MonoMod.Cil.ILContext.Manipulator, object?>? ownerSelector = null)
        {
            if (maxDegreeOfParallelism < 1)
                throw new ArgumentOutOfRangeException(nameof(maxDegreeOfParallelism));

            lock (transactionLock)
            {
                if (!ReferenceEquals(activeTransaction, this) || Interlocked.CompareExchange(ref state, 1, 0) != 0)
                    throw new InvalidOperationException("The ILHook transaction is not active");
                Volatile.Write(ref activeTransaction, null);
            }

            var snapshot = pending.Values
                .OrderBy(item => item.Order)
                .ThenBy(item => item.LocalSequence)
                .ThenBy(item => item.GlobalSequence)
                .ToArray();

            var orderedTargets = new List<PendingTarget>();
            var seenTargets = new HashSet<PendingTarget>();
            foreach (var item in snapshot)
            {
                if (targets.TryGetValue(item.Hook.ManagedState, out var target) && seenTargets.Add(target))
                    orderedTargets.Add(target);
            }
            foreach (var target in targets.Values.OrderBy(target => target.FirstSequence))
                if (seenTargets.Add(target))
                    orderedTargets.Add(target);

            var hooksCommitted = 0;
            var targetsCommitted = 0;
            try
            {
                void Commit(PendingTarget target)
                {
                    var hooks = CommitTarget(target, ownerSelector);
                    if (hooks != 0)
                    {
                        Interlocked.Add(ref hooksCommitted, hooks);
                        Interlocked.Increment(ref targetsCommitted);
                    }
                }

                if (maxDegreeOfParallelism == 1)
                {
                    foreach (var target in orderedTargets)
                        Commit(target);
                }
                else
                {
                    Parallel.ForEach(orderedTargets, new ParallelOptions {
                        MaxDegreeOfParallelism = maxDegreeOfParallelism
                    }, Commit);
                }

                Volatile.Write(ref state, 2);
                return (hooksCommitted, targetsCommitted);
            }
            finally
            {
                CancelPendingTargets();
                foreach (var item in pending.Keys)
                {
                    pendingOwners.TryRemove(item, out _);
                    item.SetTransactionPending(false);
                }
                pending.Clear();
                if (Volatile.Read(ref state) != 2)
                    Volatile.Write(ref state, 3);
            }
        }

        private bool HasPendingHooks(DetourManager.ManagedDetourState target)
            => pending.Values.Any(item => ReferenceEquals(item.Hook.ManagedState, target));

        private void FlushTarget(PendingTarget target)
            => CommitTarget(target, null);

        private int CommitTarget(PendingTarget target,
            Func<MonoMod.Cil.ILContext.Manipulator, object?>? ownerSelector)
        {
            List<ILHook> hooks;
            DetourManager.SingleILHookState[] hookStates;

            lock (target.Gate)
            {
                var lockTaken = false;
                try
                {
                    target.State.detourLock.Enter(ref lockTaken);
                    if (!targets.TryGetValue(target.State, out var current) || !ReferenceEquals(current, target))
                        return 0;

                    hooks = pending.Values
                        .Where(item => ReferenceEquals(item.Hook.ManagedState, target.State))
                        .OrderBy(item => item.Order)
                        .ThenBy(item => item.LocalSequence)
                        .ThenBy(item => item.GlobalSequence)
                        .Select(item => item.Hook)
                        .ToList();

                    foreach (var hook in hooks)
                    {
                        pending.TryRemove(hook, out _);
                        pendingOwners.TryRemove(hook, out _);
                    }
                    hookStates = hooks.Select(hook => hook.HookState).ToArray();

                    try
                    {
                        if (hookStates.Length != 0)
                        {
                            target.State.AddILHooksBatch(
                                hookStates,
                                manipulator => EnterManipulatorGate(manipulator, ownerSelector),
                                takeLock: false,
                                invokeEvents: false
                            );
                        }
                    }
                    finally
                    {
                        foreach (var hook in hooks)
                            hook.SetTransactionPending(false);

                        if (!HasPendingHooks(target.State))
                        {
                            target.State.DeactivateILHookTransactionGate(target.BeforeInvoke, target.Factory);
                            targets.TryRemove(target.State, out _);
                        }
                    }
                }
                finally
                {
                    if (lockTaken)
                        target.State.detourLock.Exit(true);
                }
            }

            target.State.InvokeILHooksApplied(hookStates);
            return hooks.Count;
        }

        private void CancelPendingTargets()
        {
            foreach (var target in targets.Values)
            {
                lock (target.Gate)
                {
                    var lockTaken = false;
                    try
                    {
                        target.State.detourLock.Enter(ref lockTaken);
                        if (!targets.TryGetValue(target.State, out var current) || !ReferenceEquals(current, target))
                            continue;

                        foreach (var item in pending.Values.Where(item => ReferenceEquals(item.Hook.ManagedState, target.State)))
                        {
                            pending.TryRemove(item.Hook, out _);
                            pendingOwners.TryRemove(item.Hook, out _);
                            item.Hook.SetTransactionPending(false);
                        }

                        target.State.DeactivateILHookTransactionGate(target.BeforeInvoke, target.Factory);
                        targets.TryRemove(target.State, out _);
                    }
                    finally
                    {
                        if (lockTaken)
                            target.State.detourLock.Exit(true);
                    }
                }
            }
        }

        private IDisposable EnterManipulatorGate(MonoMod.Cil.ILContext.Manipulator manipulator,
            Func<MonoMod.Cil.ILContext.Manipulator, object?>? ownerSelector)
        {
            var owner = ownerSelector?.Invoke(manipulator) ?? manipulator.Method.DeclaringType?.Assembly;
            var gate = owner is null ? unknownOwnerGate : ownerGates.GetOrAdd(owner, static _ => new object());
            return new MonitorScope(gate);
        }

        /// <summary>
        /// Cancels any hooks which have not yet been committed.
        /// </summary>
        public void Dispose()
        {
            lock (transactionLock)
            {
                if (ReferenceEquals(activeTransaction, this))
                    Volatile.Write(ref activeTransaction, null);
            }

            if (Interlocked.CompareExchange(ref state, 3, 0) != 0)
                return;

            CancelPendingTargets();
            foreach (var hook in pending.Keys)
            {
                pendingOwners.TryRemove(hook, out _);
                hook.SetTransactionPending(false);
            }
            pending.Clear();
        }
    }
}
