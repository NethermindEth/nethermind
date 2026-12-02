// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only


using System.Text.Json;
using Nethermind.Serialization.Json;

namespace Nethermind.Specs.ChainSpecStyle;

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;

public class ChainSpecParametersProvider : IChainSpecParametersProvider
{
    private readonly Dictionary<string, JsonElement> _chainSpecParameters;
    private readonly Dictionary<Type, IChainSpecEngineParameters> _instances = [];
    private readonly IJsonSerializer _jsonSerializer;

    public string SealEngineType { get; }

    public ChainSpecParametersProvider(Dictionary<string, JsonElement> engineParameters, IJsonSerializer jsonSerializer)
    {
        _chainSpecParameters = new Dictionary<string, JsonElement>(engineParameters, StringComparer.InvariantCultureIgnoreCase);
        _jsonSerializer = jsonSerializer;

        InitializeInstances();
        RejectUnknownEngineParameters();
        SealEngineType = CalculateSealEngineType();
    }

    private void RejectUnknownEngineParameters()
    {
        HashSet<string> knownEngineNames = [with(StringComparer.InvariantCultureIgnoreCase), .. _instances.Values.Select(static parameters => parameters.EngineName)];

        List<string> unknownEngineNames = [];
        foreach (string engineName in _chainSpecParameters.Keys)
        {
            if (!knownEngineNames.Contains(engineName))
            {
                unknownEngineNames.Add(engineName);
            }
        }

        if (unknownEngineNames.Count > 0)
        {
            throw new InvalidOperationException(
                $"No loaded plugin handles the chain spec engine sections {string.Join(", ", unknownEngineNames)}; the plugin for this chain is probably missing.");
        }
    }

    private string CalculateSealEngineType()
    {
        string? result = null;
        foreach (IChainSpecEngineParameters item in _instances.Values)
        {
            if (item.SealEngineType is not null)
            {
                if (result is not null)
                {
                    throw new InvalidOperationException("Multiple seal engines in chain spec");
                }

                result = item.SealEngineType;
            }
        }

        return result ?? throw new InvalidOperationException(NoSealEngineMessage());
    }

    // Names the engine sections no loaded plugin claims (e.g. "clique"), which would otherwise surface only as a
    // missing seal engine.
    private string NoSealEngineMessage()
    {
        List<string> unrecognized = [];
        foreach (string name in _chainSpecParameters.Keys)
        {
            bool recognized = false;
            foreach (IChainSpecEngineParameters instance in _instances.Values)
            {
                if (string.Equals(instance.EngineName, name, StringComparison.InvariantCultureIgnoreCase))
                {
                    recognized = true;
                    break;
                }
            }

            if (!recognized)
            {
                unrecognized.Add(name);
            }
        }

        return unrecognized.Count == 0
            ? "No seal engine in chain spec"
            : $"No seal engine in chain spec; unrecognized engine(s): {string.Join(", ", unrecognized)}";
    }

    private void InitializeInstances()
    {
        IEnumerable<Type> types = TypeDiscovery.FindNethermindBasedTypes(typeof(IChainSpecEngineParameters)).Where(static x => x.IsClass);
        foreach (Type type in types)
        {
            IChainSpecEngineParameters instance = (IChainSpecEngineParameters)Activator.CreateInstance(type)!;
            if (_chainSpecParameters.TryGetValue(instance.EngineName, out JsonElement json))
            {
                object? instanceFromJson = _jsonSerializer.Deserialize(json.ToString(), type);
                _instances[type] = instanceFromJson is IChainSpecEngineParameters chainSpecEngineParameters
                    ? chainSpecEngineParameters
                    : throw new InvalidOperationException($"Could not deserialize chain spec engine parameters of type {type.Name}");
            }
        }
    }

    public IEnumerable<IChainSpecEngineParameters> AllChainSpecParameters => _instances.Values;

    public T GetChainSpecParameters<T>() where T : IChainSpecEngineParameters => (T)_instances[typeof(T)];
}
