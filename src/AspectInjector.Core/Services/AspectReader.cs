using AspectInjector.Broker;
using AspectInjector.Core.Contracts;
using AspectInjector.Core.Extensions;
using AspectInjector.Core.Models;
using AspectInjector.Rules;
using FluentIL.Logging;
using Mono.Cecil;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace AspectInjector.Core.Services
{
    public class AspectReader : IAspectReader
    {
        // A reused reader must not keep completed assemblies or another reader's effects alive.
        private readonly ConditionalWeakTable<TypeDefinition, AspectDefinition> _cache = new();

        private readonly IEnumerable<IEffectReader> _effectExtractors;
        private readonly ILogger _log;

        public AspectReader(IEnumerable<IEffectReader> effectExtractors, ILogger logger)
        {
            _effectExtractors = effectExtractors;
            _log = logger;
        }

        public IReadOnlyCollection<AspectDefinition> ReadAll(AssemblyDefinition assembly)
        {
            return assembly.Modules.SelectMany(m => m.GetTypes().Select(Read).Where(a => a != null)).Where(a => a.Validate(_log)).ToList();
        }

        public AspectDefinition Read(TypeDefinition type) => _cache.GetValue(type, ExtractAspect);

        private AspectDefinition ExtractAspect(TypeDefinition type)
        {
            var effects = ExtractEffects(type).ToList();
            var aspect = ExtractAspectAttribute(type);

            if (aspect != null)
                return new AspectDefinition
                {
                    Host = type,
                    Scope = aspect.GetConstructorValue<Scope>(0),
                    Factory = aspect.GetPropertyValue<TypeReference>(nameof(Aspect.Factory)),
                    Effects = effects
                };

            if (effects.Any())
                _log.Log(EffectRules.EffectMustBePartOfAspect, type, type.Name);

            return null;
        }

        private CustomAttribute ExtractAspectAttribute(TypeDefinition type)
        {
            var aspectUsage = type.CustomAttributes.FirstOrDefault(ca => ca.AttributeType.FullName == WellKnownTypes.Aspect);
            return aspectUsage;
        }

        private IEnumerable<Effect> ExtractEffects(TypeDefinition type)
        {
            var effects = Enumerable.Empty<Effect>();

            effects = effects.Concat(ExtractEffectsFromProvider(type));
            effects = effects.Concat(type.Methods.SelectMany(ExtractEffectsFromProvider));

            return effects;
        }

        private List<Effect> ExtractEffectsFromProvider(ICustomAttributeProvider host)
        {
            var effects = new List<Effect>();

            foreach (var extractor in _effectExtractors)
                effects.AddRange(extractor.Read(host));

            return effects;
        }
    }
}
