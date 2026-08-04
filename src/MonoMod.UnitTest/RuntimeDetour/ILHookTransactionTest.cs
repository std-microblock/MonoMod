extern alias New;

using Mono.Cecil.Cil;
using MonoMod.Cil;
using New::MonoMod.RuntimeDetour;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;
using Xunit.Abstractions;

namespace MonoMod.UnitTest
{
    [Collection("RuntimeDetour")]
    public class ILHookTransactionTest : TestBase
    {
        public ILHookTransactionTest(ITestOutputHelper helper) : base(helper)
        {
        }

        [Fact]
        public void InvokingPendingTargetFlushesOnlyThatTarget()
        {
            var firstManipulatorCalls = 0;
            var additionalFirstManipulatorCalls = 0;
            var secondManipulatorCalls = 0;

            using var transaction = ILHookTransaction.Begin();
            using var firstHook = new ILHook(
                typeof(ILHookTransactionTest).GetMethod(nameof(FirstTarget), BindingFlags.Static | BindingFlags.NonPublic)!,
                il =>
                {
                    firstManipulatorCalls++;
                    AddOneToReturnValue(il);
                });
            using var additionalFirstHook = new ILHook(
                typeof(ILHookTransactionTest).GetMethod(nameof(FirstTarget), BindingFlags.Static | BindingFlags.NonPublic)!,
                il =>
                {
                    additionalFirstManipulatorCalls++;
                    AddOneToReturnValue(il);
                });
            using var secondHook = new ILHook(
                typeof(ILHookTransactionTest).GetMethod(nameof(SecondTarget), BindingFlags.Static | BindingFlags.NonPublic)!,
                il =>
                {
                    secondManipulatorCalls++;
                    AddOneToReturnValue(il);
                });

            Assert.Equal(3, transaction.PendingCount);
            Assert.Equal(3, FirstTarget());
            Assert.Equal(1, firstManipulatorCalls);
            Assert.Equal(1, additionalFirstManipulatorCalls);
            Assert.Equal(0, secondManipulatorCalls);
            Assert.Equal(1, transaction.PendingCount);

            var result = transaction.Flush();
            Assert.Equal(1, result.Hooks);
            Assert.Equal(1, result.Targets);
            Assert.Equal(1, secondManipulatorCalls);
            Assert.Equal(2, SecondTarget());
        }

        [Fact]
        public void ImmediateOrderCommitsBeforeApplyReturns()
        {
            var manipulatorCalls = 0;

            using var transaction = ILHookTransaction.Begin();
            using var deferredHook = new ILHook(
                typeof(ILHookTransactionTest).GetMethod(nameof(SecondTarget), BindingFlags.Static | BindingFlags.NonPublic)!,
                AddOneToReturnValue);
            using (ILHookTransaction.EnterOrder(0, flushImmediately: true))
            using (var immediateHook = new ILHook(
                typeof(ILHookTransactionTest).GetMethod(nameof(FirstTarget), BindingFlags.Static | BindingFlags.NonPublic)!,
                il =>
                {
                    manipulatorCalls++;
                    AddOneToReturnValue(il);
                }))
            {
                Assert.Equal(1, manipulatorCalls);
                Assert.Equal(2, FirstTarget());
                Assert.Equal(1, transaction.PendingCount);
            }

            var result = transaction.Flush();
            Assert.Equal(1, result.Hooks);
            Assert.Equal(1, result.Targets);
            Assert.Equal(2, SecondTarget());
        }

        [Fact]
        public void DisposingTransactionCancelsPendingGate()
        {
            using var transaction = ILHookTransaction.Begin();
            using var hook = new ILHook(
                typeof(ILHookTransactionTest).GetMethod(nameof(FirstTarget), BindingFlags.Static | BindingFlags.NonPublic)!,
                AddOneToReturnValue);

            Assert.True(hook.IsApplied);
            Assert.Equal(1, transaction.PendingCount);

            transaction.Dispose();

            Assert.False(hook.IsApplied);
            Assert.Equal(1, FirstTarget());
        }

        private static void AddOneToReturnValue(ILContext il)
        {
            var cursor = new ILCursor(il);
            cursor.GotoNext(MoveType.Before, instruction => instruction.OpCode == OpCodes.Ret);
            cursor.Emit(OpCodes.Ldc_I4_1);
            cursor.Emit(OpCodes.Add);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FirstTarget()
            => 1;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SecondTarget()
            => 1;
    }
}
