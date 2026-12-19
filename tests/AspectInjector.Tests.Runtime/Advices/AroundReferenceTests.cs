using AspectInjector.Broker;
using System;
using System.Collections.Generic;
using Xunit;

namespace AspectInjector.Tests.Runtime.Advices
{
    public class AroundReferenceTests
    {
        [Fact]
        public void EventHandlerSeesTheAssignmentBeforeTheAdviceReturns()
        {
            var target = new TargetObject();
            target.Changed += () => target.Log.Add($"event {target.Value}");
            target.Set(5);
            Assert.Equal(5, target.Value);
            Assert.Equal(new[] { "before", "event 5", "finally 5" }, target.Log);
        }

        [Fact]
        public void ExceptionalExitPreservesWritesAndRunsAdviceFinally()
        {
            var target = new TargetObject();
            var error = Assert.Throws<InvalidOperationException>(() => target.Set(-7));
            Assert.Equal("failed after assigning", error.Message);
            Assert.Equal(-7, target.Value);
            Assert.Equal(new[] { "before", "finally -7" }, target.Log);
        }

        [Fact]
        public void AliasedParametersReferToTheSameStorage()
        {
            var value = 0;
            var result = AssignAndRead(ref value, ref value);
            Assert.Equal(9, result);
            Assert.Equal(9, value);
        }

        [Fact]
        public void EqualValuesInDifferentLocationsStayIndependent()
        {
            var first = 0;
            var second = 0;
            Assert.Equal(0, AssignAndRead(ref first, ref second));
            Assert.Equal(9, first);
            Assert.Equal(0, second);
        }

        [Fact]
        public void GenericReferencesAndOutParametersStayLive()
        {
            string value = "old";
            Assert.Equal("new", AssignGeneric(ref value, ref value, "new", out var observed));
            Assert.Equal("new", observed);
            Assert.Equal("new", value);
        }

        [Fact]
        public void TwoAdvicesCanCallTheTargetMoreThanOnce()
        {
            var value = 1;
            Assert.Equal(3, IncrementAndRead(ref value, ref value));
            Assert.Equal(3, value);
        }

        [Fact]
        public void ReferencesOnAGenericTypeCanHaveDifferentTypes()
        {
            var holder = new Holder<string>();
            var value = "original";
            var writes = 0;
            Assert.Equal("changed", holder.Set(ref value, ref writes, ref value, "changed"));
            Assert.Equal(1, writes);
            Assert.Equal("changed", value);
        }

        [Fact]
        public void ConditionalDelegateKeepsItsOriginalSignature()
        {
            var value = 1;
            Assert.Equal(2, UseTarget(ref value));
            Assert.Equal(2, value);
            Assert.Equal(21, UseAlternate(ref value));
            Assert.Equal(21, value);
        }

        [Fact]
        public void AdviceCanStillChangeTheArgumentArray()
        {
            var value = 1;
            Increment(ref value);
            Assert.Equal(4, value);
        }

        [PassThrough]
        private static int AssignAndRead(ref int first, ref int second)
        {
            first = 9;
            return second;
        }

        [PassThrough]
        private static T AssignGeneric<T>(ref T first, ref T second, T value, out T observed)
        {
            first = value;
            observed = second;
            return observed;
        }

        [PassThrough, Twice]
        private static int IncrementAndRead(ref int first, ref int second)
        {
            first++;
            return second;
        }

        private sealed class Holder<T>
        {
            [PassThrough]
            public T Set(ref T first, ref int writes, ref T second, T value)
            {
                first = value;
                writes++;
                return second;
            }
        }

        [Choose]
        private static int UseTarget(ref int value) => ++value;

        [Choose]
        private static int UseAlternate(ref int value) => throw new InvalidOperationException();

        [PassThrough, EditArguments]
        private static void Increment(ref int value) => value++;

        public class TargetObject
        {
            private int _value;
            public int Value => _value;
            public event Action Changed;
            public List<string> Log { get; } = new List<string>();
            public void Set(int value) => Update(ref _value, value);

            [Observe]
            private void Update(ref int field, int value)
            {
                field = value;
                if (value < 0)
                    throw new InvalidOperationException("failed after assigning");
                Changed?.Invoke();
            }
        }

        [Aspect(Scope.PerInstance)]
        [Injection(typeof(Observe))]
        public class Observe : Attribute
        {
            [Advice(Kind.Around)]
            public object Around([Argument(Source.Instance)] object instance,
                [Argument(Source.Target)] Func<object[], object> target,
                [Argument(Source.Arguments)] object[] args)
            {
                var owner = (TargetObject)instance;
                owner.Log.Add("before");
                try
                {
                    return target(args);
                }
                finally
                {
                    owner.Log.Add($"finally {owner.Value}");
                }
            }
        }

        [Aspect(Scope.Global)]
        [Injection(typeof(PassThrough), Priority = 1)]
        public class PassThrough : Attribute
        {
            [Advice(Kind.Around)]
            public object Around([Argument(Source.Target)] Func<object[], object> target,
                [Argument(Source.Arguments)] object[] args) => target(args);
        }

        [Aspect(Scope.Global)]
        [Injection(typeof(Twice))]
        public class Twice : Attribute
        {
            [Advice(Kind.Around)]
            public object Around([Argument(Source.Name)] string name, [Argument(Source.Type)] Type type,
                [Argument(Source.Arguments)] object[] args, [Argument(Source.Target)] Func<object[], object> target)
            {
                Assert.Equal(nameof(IncrementAndRead), name);
                Assert.Equal(typeof(AroundReferenceTests), type);
                target(args);
                return target(args);
            }
        }

        [Aspect(Scope.Global)]
        [Injection(typeof(Choose))]
        public class Choose : Attribute
        {
            [Advice(Kind.Around)]
            public object Around([Argument(Source.Name)] string name,
                [Argument(Source.Target)] Func<object[], object> target, [Argument(Source.Arguments)] object[] args)
                => (name == nameof(UseTarget) ? target : Alternate)(args);

            private static object Alternate(object[] args) => args[0] = 21;
        }

        [Aspect(Scope.Global)]
        [Injection(typeof(EditArguments))]
        public class EditArguments : Attribute
        {
            [Advice(Kind.Around)]
            public object Around([Argument(Source.Arguments)] object[] args,
                [Argument(Source.Target)] Func<object[], object> target)
            {
                args[0] = 2;
                var result = target(args);
                Assert.Equal(3, args[0]);
                args[0] = 4;
                return result;
            }
        }
    }
}
