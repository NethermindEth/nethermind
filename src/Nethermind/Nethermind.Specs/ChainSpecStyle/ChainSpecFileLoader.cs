// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Nethermind.Logging;
using Nethermind.Serialization.Json;

namespace Nethermind.Specs.ChainSpecStyle;

public class ChainSpecFileLoader
{
    private readonly Dictionary<string, IChainSpecLoader> _chainSpecLoaders;
    private readonly ILogger _logger;

    /// <param name="bogotaTimestampOverride">The Bogota activation timestamp to use instead of the one in the file; <c>null</c> keeps the file's.</param>
    public ChainSpecFileLoader(IJsonSerializer serializer, ILogManager logManager, ulong? bogotaTimestampOverride = null)
    {
        AutoDetectingChainSpecLoader jsonLoader = new(serializer, logManager, bogotaTimestampOverride);
        _chainSpecLoaders = new Dictionary<string, IChainSpecLoader>
        {
            { ".json", jsonLoader },
            { ".zst", new ZstdChainSpecLoader(jsonLoader) }
        };
        _logger = logManager.GetClassLogger<ChainSpecFileLoader>();
    }

    public ChainSpec LoadEmbeddedOrFromFile(string fileName)
    {
        fileName = NormalizeFileName(fileName);
        string extension = Path.GetExtension(fileName);

        string resourceName = FileNameToResource(fileName);
        Assembly assembly = typeof(ChainSpecFileLoader).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is not null)
        {
            if (_logger.IsInfo) _logger.Info("Loading ChainSpec from embedded resources");
            return _chainSpecLoaders[extension].Load(stream);
        }
        else
        {
            if (_logger.IsInfo) _logger.Info($"Did not find ChainSpec in embedded resources: {fileName:hide}");
            return LoadFromFile(fileName);
        }
    }

    private static string FileNameToResource(string fileName)
    {
        StringBuilder sb = new();
        sb.Append("Nethermind.Specs.");
        if (!fileName.Contains('/'))
        {
            sb.Append("chainspec/");
        }

        sb.Append(fileName);
        sb.Replace('/', '.');
        return sb.ToString();
    }

    private static string NormalizeFileName(string fileName)
    {
        string extension = Path.GetExtension(fileName);
        return extension == "" ? $"{fileName}.json" : fileName;
    }

    private ChainSpec LoadFromFile(string filePath)
    {
        filePath = CheckEmbeddedChainSpec(filePath);
        string extension = Path.GetExtension(filePath);
        if (_logger.IsInfo) _logger.Info($"Loading ChainSpec from file: {filePath:hide}");
        using FileStream fileStream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return _chainSpecLoaders[extension].Load(fileStream);
    }

    private static string CheckEmbeddedChainSpec(string filePath)
    {
        filePath = filePath.GetApplicationResourcePath();
        if (!File.Exists(filePath))
        {
            StringBuilder missingChainspecFileMessage = new($"ChainSpec file does not exist {filePath}");
            try
            {
                missingChainspecFileMessage.AppendLine().AppendLine("Did you mean any of these:");
                string directoryName = Path.GetDirectoryName(filePath) ?? ".";
                string[] jsonFiles = Directory.GetFiles(directoryName, "*.json");
                string[] zstdFiles = Directory.GetFiles(directoryName, "*.zst");

                foreach (string configFile in jsonFiles)
                {
                    missingChainspecFileMessage.AppendLine($"  * {configFile}");
                }

                foreach (string configFile in zstdFiles)
                {
                    missingChainspecFileMessage.AppendLine($"  * {configFile}");
                }
            }
            catch (Exception e)
            {
                throw new FileNotFoundException(missingChainspecFileMessage.ToString(), e);
            }
            throw new FileNotFoundException(missingChainspecFileMessage.ToString());
        }

        return filePath;
    }
}
