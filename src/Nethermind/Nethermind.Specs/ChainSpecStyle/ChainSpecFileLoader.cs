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

    public ChainSpecFileLoader(IJsonSerializer serializer, ILogManager logManager)
    {
        AutoDetectingChainSpecLoader jsonLoader = new(serializer, logManager);
        _chainSpecLoaders = new Dictionary<string, IChainSpecLoader>
        {
            { ".json", jsonLoader },
            { ".zst", new ZstdChainSpecLoader(jsonLoader) }
        };
        _logger = logManager.GetClassLogger<ChainSpecFileLoader>();
    }

    public ChainSpec LoadEmbeddedOrFromFile(string fileName)
    {
        using Stream stream = OpenEmbeddedOrFile(fileName);
        return _chainSpecLoaders[Path.GetExtension(NormalizeFileName(fileName))].Load(stream);
    }

    /// <summary>Opens what <see cref="LoadEmbeddedOrFromFile"/> reads for <paramref name="fileName"/>, for a reader of its own: the embedded resource or, without one, the file.</summary>
    public Stream OpenEmbeddedOrFile(string fileName)
    {
        fileName = NormalizeFileName(fileName);

        string resourceName = FileNameToResource(fileName);
        Assembly assembly = typeof(ChainSpecFileLoader).Assembly;
        Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is not null)
        {
            if (_logger.IsInfo) _logger.Info("Loading ChainSpec from embedded resources");
            return stream;
        }
        else
        {
            if (_logger.IsInfo) _logger.Info($"Did not find ChainSpec in embedded resources: {fileName:hide}");
            return OpenFile(fileName);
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

    private FileStream OpenFile(string filePath)
    {
        filePath = CheckEmbeddedChainSpec(filePath);
        if (_logger.IsInfo) _logger.Info($"Loading ChainSpec from file: {filePath:hide}");
        return new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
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
