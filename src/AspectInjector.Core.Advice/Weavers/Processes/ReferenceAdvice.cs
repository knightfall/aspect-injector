using AspectInjector.Broker;
using AspectInjector.Core.Advice.Effects;
using AspectInjector.Core.Models;
using FluentIL;
using FluentIL.Extensions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using System.Collections.Generic;
using System.Linq;

namespace AspectInjector.Core.Advice.Weavers.Processes
{
    // A Func<object[], object> cannot close over managed references. For direct calls
    // to target(args), specialize the advice with extra ref parameters on the stack.
    // The original advice and its public signature remain available for all other uses.
    internal sealed class ReferenceAdvice
    {
        public MethodReference Method { get; }
        public MethodReference DelegateConstructor { get; }

        private ReferenceAdvice(MethodDefinition specialization, TypeDefinition target, TypeReference[] types)
        {
            Method = specialization.MakeGenericInstanceMethod(types);
            DelegateConstructor = target.Methods.Single(m => m.IsConstructor)
                .MakeReference(target.MakeGenericInstanceType(types));
        }

        private static HashSet<Instruction> FindCalls(AroundAdviceEffect effect, ModuleDefinition module)
        {
            var advice = effect.Method;
            if (advice.Module != module || !advice.HasBody || advice.IsVirtual || advice.IsSynchronized)
                return null;

            var targets = effect.Arguments.Where(a => a.Source == Source.Target).ToArray();
            var arrays = effect.Arguments.Where(a => a.Source == Source.Arguments).ToArray();
            if (targets.Length != 1 || arrays.Length != 1)
                return null;

            var calls = DirectCalls(advice, targets[0].Parameter, arrays[0].Parameter);
            return calls?.Count > 0 ? calls : null;
        }

        public static ReferenceAdvice TryCreate(AroundAdviceEffect effect, MethodDefinition target, IEnumerable<Effect> effects)
        {
            if (target.DeclaringType.IsValueType || target.ReturnType.IsByReference)
                return null;

            var calls = FindCalls(effect, target.Module);
            if (calls == null || effects.OfType<AroundAdviceEffect>().Any(other =>
                other != effect && FindCalls(other, target.Module) == null))
                return null;

            var advice = effect.Method;
            var targetArgument = effect.Arguments.Single(a => a.Source == Source.Target).Parameter;
            var types = target.Parameters.Where(p => p.ParameterType.IsByReference)
                .Select(p => ((ByReferenceType)p.ParameterType).ElementType).ToArray();
            var callback = GetDelegate(target.Module, types.Length);
            var name = $"{Constants.Prefix}forward_{advice.MetadataToken.ToUInt32()}_{types.Length}";
            var specialized = advice.DeclaringType.Methods.FirstOrDefault(m => m.Name == name);
            if (specialized == null)
            {
                specialized = new MethodDefinition(name, MethodAttributes.Assembly | MethodAttributes.HideBySig, advice.ReturnType);
                advice.DeclaringType.Methods.Add(specialized);
                AddTypeParameters(specialized, types.Length);
                var closed = callback.MakeGenericInstanceType(specialized.GenericParameters.ToArray());
                foreach (var p in advice.Parameters)
                    specialized.Parameters.Add(new ParameterDefinition(p == targetArgument ? closed : p.ParameterType));
                foreach (var parameter in specialized.GenericParameters)
                    specialized.Parameters.Add(new ParameterDefinition(new ByReferenceType(parameter)));

                var invoke = callback.Methods.Single(m => m.Name == "Invoke").MakeReference(closed);
                CopyBody(advice, specialized, calls, invoke);
                specialized.Mark(target.Module.ImportStandardType(WellKnownTypes.CompilerGeneratedAttribute));
            }

            return new ReferenceAdvice(specialized, callback, types);
        }

        // Only forward an unmodified argument array directly to its paired target.
        // Escaping delegates, rewritten arrays and arbitrary call sites keep the Func ABI.
        private static HashSet<Instruction> DirectCalls(MethodDefinition advice, ParameterDefinition target, ParameterDefinition args)
        {
            var calls = new HashSet<Instruction>();
            var branches = new HashSet<Instruction>();
            foreach (var instruction in advice.Body.Instructions)
            {
                if (instruction.Operand is Instruction branch)
                    branches.Add(branch);
                else if (instruction.Operand is Instruction[] cases)
                    branches.UnionWith(cases);
                else if (Loads(instruction, target))
                {
                    var load = instruction.Next;
                    var call = load?.Next;
                    if (load == null || !Loads(load, args) || call?.OpCode != OpCodes.Callvirt ||
                        !(call.Operand is MethodReference method) || method.Name != "Invoke" ||
                        !method.DeclaringType.Match(WellKnownTypes.Func_ObjectArray_Object))
                        return null;

                    calls.Add(call);
                }
                else if (Loads(instruction, args))
                {
                    if (!calls.Contains(instruction.Next))
                        return null;
                }
                else if (instruction.Operand == target || instruction.Operand == args)
                    return null;
            }

            // A conditional delegate can jump straight to the array load or Invoke
            // with a different Func on the stack. Require a single entry to the pair.
            return calls.Any(i => branches.Contains(i) || branches.Contains(i.Previous)) ? null : calls;
        }

        private static bool Loads(Instruction i, ParameterDefinition parameter)
        {
            // Advice methods are instance methods, so argument zero is this.
            switch (i.OpCode.Code)
            {
                case Code.Ldarg_1: return parameter.Index == 0;
                case Code.Ldarg_2: return parameter.Index == 1;
                case Code.Ldarg_3: return parameter.Index == 2;
                case Code.Ldarg:
                case Code.Ldarg_S: return i.Operand == parameter;
                default: return false;
            }
        }

        // Share one internal delegate per arity across different targets and advice.
        private static TypeDefinition GetDelegate(ModuleDefinition module, int count)
        {
            var name = Constants.Prefix + "RefTarget`" + count;
            var existing = module.GetType(name);
            if (existing != null)
                return existing;

            var type = new TypeDefinition("", name, TypeAttributes.NotPublic | TypeAttributes.Sealed,
                module.ImportStandardType(new StandardType("System", "MulticastDelegate")));
            module.Types.Add(type);
            var marker = module.ImportStandardType(WellKnownTypes.CompilerGeneratedAttribute).Resolve();
            type.CustomAttributes.Add(new CustomAttribute(module.ImportReference(marker.Methods.Single(m => m.IsConstructor))));
            AddTypeParameters(type, count);

            var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig |
                MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, module.TypeSystem.Void) { IsRuntime = true };
            ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
            type.Methods.Add(ctor);

            var invoke = new MethodDefinition("Invoke", MethodAttributes.Public | MethodAttributes.HideBySig |
                MethodAttributes.Virtual | MethodAttributes.NewSlot, module.TypeSystem.Object) { IsRuntime = true };
            invoke.Parameters.Add(new ParameterDefinition(module.ImportStandardType(WellKnownTypes.Object_Array)));
            foreach (var parameter in type.GenericParameters)
                invoke.Parameters.Add(new ParameterDefinition(new ByReferenceType(parameter)));
            type.Methods.Add(invoke);
            return type;
        }

        private static void AddTypeParameters(IGenericParameterProvider provider, int count)
        {
            for (var i = 0; i < count; i++)
                provider.GenericParameters.Add(new GenericParameter("T" + i, provider));
        }

        private static void CopyBody(MethodDefinition source, MethodDefinition copy, HashSet<Instruction> calls, MethodReference invoke)
        {
            var body = copy.Body;
            body.InitLocals = source.Body.InitLocals;
            foreach (var variable in source.Body.Variables)
                body.Variables.Add(new VariableDefinition(variable.VariableType));

            // Map the whole control flow, including switch tables and protected regions.
            var map = source.Body.Instructions.ToDictionary(i => i, _ => Instruction.Create(OpCodes.Nop));
            Instruction Map(Instruction i) => i == null ? null : map[i];
            foreach (var i in source.Body.Instructions)
            {
                var emitted = map[i];
                body.Instructions.Add(emitted);
                if (calls.Contains(i))
                {
                    emitted.OpCode = OpCodes.Ldarg;
                    emitted.Operand = copy.Parameters[source.Parameters.Count];
                    for (var index = source.Parameters.Count + 1; index < copy.Parameters.Count; index++)
                        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, copy.Parameters[index]));
                    body.Instructions.Add(Instruction.Create(OpCodes.Callvirt, invoke));
                    continue;
                }

                emitted.OpCode = i.OpCode;
                emitted.Operand = i.Operand switch
                {
                    Instruction branch => Map(branch),
                    Instruction[] branches => branches.Select(Map).ToArray(),
                    VariableDefinition local => body.Variables[local.Index],
                    ParameterDefinition p => p.Index < 0 ? body.ThisParameter : copy.Parameters[p.Index],
                    _ => i.Operand
                };
            }
            foreach (var handler in source.Body.ExceptionHandlers)
                body.ExceptionHandlers.Add(new ExceptionHandler(handler.HandlerType)
                {
                    CatchType = handler.CatchType,
                    TryStart = Map(handler.TryStart),
                    TryEnd = Map(handler.TryEnd),
                    HandlerStart = Map(handler.HandlerStart),
                    HandlerEnd = Map(handler.HandlerEnd),
                    FilterStart = Map(handler.FilterStart)
                });

            // Keep breakpoints and exception locations on the user's original advice.
            if (source.DebugInformation.HasSequencePoints)
                foreach (var pair in source.DebugInformation.GetSequencePointMapping())
                {
                    var point = pair.Value;
                    copy.DebugInformation.SequencePoints.Add(new SequencePoint(Map(pair.Key), point.Document)
                    {
                        StartLine = point.StartLine,
                        StartColumn = point.StartColumn,
                        EndLine = point.EndLine,
                        EndColumn = point.EndColumn
                    });
                }

            // Inserted loads can push formerly short branches out of range.
            body.SimplifyMacros();
            body.OptimizeMacros();
        }
    }
}
