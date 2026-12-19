using AspectInjector.Core.Advice.Effects;
using AspectInjector.Core.Extensions;
using AspectInjector.Core.Models;
using FluentIL;
using FluentIL.Extensions;
using FluentIL.Logging;
using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Linq;

namespace AspectInjector.Core.Advice.Weavers.Processes
{
    internal class AfterIteratorWeaveProcess : AfterStateMachineWeaveProcessBase
    {       
        public AfterIteratorWeaveProcess(ILogger log, MethodDefinition target, InjectionDefinition injection)
            : base(log, target, injection)
        {
            SetStateMachine(GetStateMachine());
        }

        private TypeReference GetStateMachine()
        {
            var smRef = _method.CustomAttributes.First(ca => ca.AttributeType.Match(StandardType.IteratorStateMachineAttribute))
                .GetConstructorValue<TypeReference>(0);

            if (smRef.HasGenericParameters)
            {
                var smDef = smRef.Resolve();
                smRef = ((MethodReference)_method.Body.Instructions
                    .First(i => i.OpCode == OpCodes.Newobj && i.Operand is MemberReference mr && mr.DeclaringType.Resolve() == smDef).Operand).DeclaringType;
            }

            return smRef;
        }

        protected override MethodDefinition FindOrCreateAfterStateMachineMethod()
        {
            var afterMethod = _stateMachine.Methods.FirstOrDefault(m => m.Name == Constants.AfterStateMachineMethodName);

            if (afterMethod == null)
            {
                var moveNext = _stateMachine.Methods.First(m => m.Name == "MoveNext");

                afterMethod = new MethodDefinition(Constants.AfterStateMachineMethodName, MethodAttributes.Private, _stateMachine.Module.TypeSystem.Void);
                _stateMachine.Methods.Add(afterMethod);
                afterMethod.Mark(_module.ImportStandardType(WellKnownTypes.DebuggerHiddenAttribute));
                afterMethod.Body.Instead((in Cut pc) => pc.Return());

                var completed = new FieldDefinition(Constants.Prefix + "completed", FieldAttributes.Private, _module.TypeSystem.Boolean);
                _stateMachine.Fields.Add(completed);
                var self = _stateMachine.MakeSelfReference();
                var completedRef = completed.MakeReference(self);
                var afterRef = afterMethod.MakeReference(self);
                InitializeEnumerator(completedRef, (in Cut value) => value.Value(false));

                // Roslyn can return through a shared local when the iterator has a finally block.
                // Inspect the actual result and leave it on the stack for the original return.
                moveNext.Body.BeforeExit((in Cut il) =>
                {
                    var done = il.Emit(OpCodes.Nop);
                    return il.Dup().Write(OpCodes.Brtrue, done)
                        .This().Load(completedRef).Write(OpCodes.Brtrue, done)
                        .This().Store(completedRef, (in Cut value) => value.Value(true))
                        .This().Call(afterRef)
                        .Write(done);
                });
            }

            return afterMethod;
        }


        protected override Cut LoadReturnValueArgument(in Cut pc, AdviceArgument parameter)
        {
            return pc.This();
        }

        protected override Cut LoadReturnTypeArgument(in Cut pc, AdviceArgument parameter)
        {
            var returnType = _method.ReturnType.GetElementType();
            return pc.TypeOf(_stateMachine.Interfaces.Select(i => i.InterfaceType)
                .First(t => t.GetElementType().Match(returnType)));
        }

        protected override void CaptureField(FieldDefinition field, PointCut loadValue)
        {
            base.CaptureField(field, loadValue);

            var reference = field.MakeReference(_stateMachine.MakeSelfReference());
            InitializeEnumerator(reference, (in Cut value) => value.This().Load(reference));
        }

        private void InitializeEnumerator(FieldReference field, PointCut loadValue)
        {
            // GetEnumerator may reuse a disposed instance or return a new one. Initialize
            // the returned enumerator without resetting any other active enumeration.
            foreach (var factory in _stateMachine.Methods.Where(m => m.HasBody && !m.IsStatic &&
                (m.Name == "GetEnumerator" || m.Overrides.Any(o => o.Name == "GetEnumerator"))))
            {
                factory.Body.BeforeExit((in Cut cut) => cut.Dup()
                    .Write(OpCodes.Castclass, field.DeclaringType)
                    .Store(field, loadValue));
            }
        }

        protected override void InsertStateMachineCall(PointCut code)
        {
            var stateMachineCtors = _stateMachine.Methods.Where(m => m.IsConstructor).ToArray();

            foreach (var ctor in stateMachineCtors)
                _method.Body.OnCall(ctor.MakeReference(_stateMachineRef), (in Cut cut) => cut.Dup().Here(code));
        }
    }
}