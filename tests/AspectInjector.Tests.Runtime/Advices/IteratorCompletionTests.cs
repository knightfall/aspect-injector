using AspectInjector.Broker;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace AspectInjector.Tests.Runtime.Advices
{
    public class IteratorCompletionTests
    {
        [Fact]
        public void AfterRunsOnceOnTheFirstFalseReturn()
        {
            var source = new Sequence();
            using var it = source.Single(42).GetEnumerator();

            Assert.True(it.MoveNext());
            Assert.Equal(42, it.Current);
            Assert.Empty(source.Log);
            Assert.False(it.MoveNext());
            Assert.False(it.MoveNext());
            Assert.Equal(new[] { "after 42" }, source.Log);
        }

        [Fact]
        public void SharedReturnPathRunsCleanupBeforeAdvice()
        {
            var source = new Sequence();
            using var it = source.Guarded(7).GetEnumerator();
            Assert.True(it.MoveNext());
            Assert.Empty(source.Log);
            Assert.False(it.MoveNext());
            Assert.False(it.MoveNext());
            Assert.Equal(new[] { "finally", "after 7" }, source.Log);
        }

        [Fact]
        public void ReusedEnumeratorRunsAdviceForEachEnumeration()
        {
            var source = new Sequence();
            var values = source.FromList(3);
            Assert.Equal(new[] { 3, 4 }, values.ToArray());
            Assert.Equal(new[] { 3, 4 }, values.ToArray());
            Assert.Equal(new[] { "after 3", "after 3" }, source.Log);
        }

        [Fact]
        public void SimultaneousEnumeratorsHaveIndependentCompletionAndCaptureTheSameContext()
        {
            var source = new Sequence();
            var values = source.Single(11);
            using var first = values.GetEnumerator();
            using var second = values.GetEnumerator();
            Assert.True(first.MoveNext());
            Assert.True(second.MoveNext());
            Assert.False(second.MoveNext());
            Assert.False(first.MoveNext());
            Assert.False(second.MoveNext());
            Assert.Equal(new[] { "after 11", "after 11" }, source.Log);
        }

        [Fact]
        public void DisposingBeforeExhaustionOnlyRunsCleanup()
        {
            var source = new Sequence();
            using (var it = source.Guarded(8).GetEnumerator())
                Assert.True(it.MoveNext());

            Assert.Equal(new[] { "finally" }, source.Log);
        }

        [Fact]
        public void ThrowingDoesNotReportSuccessfulCompletion()
        {
            var source = new Sequence();
            using var it = source.Guarded(-1).GetEnumerator();
            Assert.True(it.MoveNext());
            Assert.Throws<InvalidOperationException>(() => it.MoveNext());
            Assert.Equal(new[] { "finally" }, source.Log);
        }

        [Fact]
        public void EmptyGenericIteratorReportsTheDeclaredReturnType()
        {
            var source = new Sequence();
            using var it = source.Empty<int>(0);
            Assert.False(it.MoveNext());
            Assert.Equal(new[] { "after 0" }, source.Log);
            Assert.Equal(typeof(IEnumerator<int>), source.ReturnType);
        }

        public class Sequence
        {
            public List<string> Log { get; } = new List<string>();
            public Type ReturnType { get; set; }

            [RecordCompletion]
            public IEnumerable<int> Single(int value)
            {
                yield return value;
            }

            [RecordCompletion]
            public IEnumerable<int> Guarded(int value)
            {
                try
                {
                    yield return value;
                    if (value < 0)
                        throw new InvalidOperationException();
                }
                finally
                {
                    Log.Add("finally");
                }
            }

            [RecordCompletion]
            public IEnumerable<int> FromList(int value)
            {
                foreach (var item in new List<int> { value, value + 1 })
                    yield return item;
            }

            [RecordCompletion]
            public IEnumerator<T> Empty<T>(int value)
            {
                yield break;
            }
        }

        [Aspect(Scope.PerInstance)]
        [Injection(typeof(RecordCompletion))]
        public class RecordCompletion : Attribute
        {
            [Advice(Kind.After, Targets = Target.Method)]
            public void After([Argument(Source.Instance)] object instance,
                [Argument(Source.Arguments)] object[] arguments,
                [Argument(Source.ReturnType)] Type type)
            {
                var source = (Sequence)instance;
                source.Log.Add($"after {arguments[0]}");
                source.ReturnType = type;
            }
        }
    }
}
