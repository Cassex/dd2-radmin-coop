using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using Mono.Cecil;

namespace Dd2RadminCoop.Plugin
{
    internal sealed class LoadedRuntimeBundle
    {
        public int Generation;
        public Assembly CoreAssembly;
        public Assembly RuntimeAssembly;
        public string StampSignature;
        public DateTime LoadedAtLocal;
    }

    /// <summary>
    /// Loads Dd2RadminCoop.Core.dll and Dd2RadminCoop.Runtime.dll strictly from memory byte arrays
    /// and renames both assemblies (plus Runtime -> Core references) via Mono.Cecil on every reload
    /// so Windows never locks the files and Mono treats each generation as an isolated type graph.
    /// </summary>
    internal sealed class HotReloadLoader
    {
        private const string CoreBaseName = "Dd2RadminCoop.Core";
        private const string RuntimeBaseName = "Dd2RadminCoop.Runtime";
        public const string StampFileName = "hotreload.stamp";

        private readonly string _pluginDirectory;
        private readonly ManualLogSource _log;
        private readonly Func<bool> _isRussian;
        private readonly ConcurrentDictionary<string, Assembly> _loadedBySimpleName = new ConcurrentDictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        private bool _resolverInstalled;
        private long _lastStampTicks = -1L;
        private string _lastStampSignature = string.Empty;

        public string RuntimeDirectory { get; }

        public HotReloadLoader(string pluginDirectory, ManualLogSource log, Func<bool> isRussian = null)
        {
            _pluginDirectory = pluginDirectory;
            _log = log;
            _isRussian = isRussian;

            string candidateSubdir = Path.Combine(pluginDirectory, "runtime");
            RuntimeDirectory = Directory.Exists(candidateSubdir) || !File.Exists(Path.Combine(pluginDirectory, RuntimeBaseName + ".dll"))
                ? candidateSubdir
                : pluginDirectory;
        }

        private string T(string en, string ru) => _isRussian != null && _isRussian() ? ru : en;

        public string ResolveRuntimeDirectory()
        {
            string subdir = Path.Combine(_pluginDirectory, "runtime");
            if (File.Exists(Path.Combine(subdir, RuntimeBaseName + ".dll")))
            {
                return subdir;
            }
            if (File.Exists(Path.Combine(_pluginDirectory, RuntimeBaseName + ".dll")))
            {
                return _pluginDirectory;
            }
            return subdir;
        }

        public string ReadCurrentStampSignature()
        {
            try
            {
                string dir = ResolveRuntimeDirectory();
                string stampPath = Path.Combine(dir, StampFileName);
                if (File.Exists(stampPath))
                {
                    long ticks = File.GetLastWriteTimeUtc(stampPath).Ticks;
                    if (ticks == _lastStampTicks && !string.IsNullOrEmpty(_lastStampSignature))
                    {
                        return _lastStampSignature;
                    }
                    string text;
                    using (var fs = new FileStream(stampPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        text = sr.ReadToEnd().Trim();
                    }
                    if (string.IsNullOrEmpty(text))
                    {
                        return string.Empty;
                    }
                    _lastStampTicks = ticks;
                    _lastStampSignature = $"stamp:{text}@{ticks}";
                    return _lastStampSignature;
                }

                string rtPath = Path.Combine(dir, RuntimeBaseName + ".dll");
                string corePath = Path.Combine(dir, CoreBaseName + ".dll");
                long rtTicks = File.Exists(rtPath) ? File.GetLastWriteTimeUtc(rtPath).Ticks : 0L;
                long coreTicks = File.Exists(corePath) ? File.GetLastWriteTimeUtc(corePath).Ticks : 0L;
                return $"mtime:{coreTicks}:{rtTicks}";
            }
            catch
            {
                return string.Empty;
            }
        }

        public LoadedRuntimeBundle LoadGeneration(int generation)
        {
            EnsureAssemblyResolverInstalled();

            string dir = ResolveRuntimeDirectory();
            string corePath = Path.Combine(dir, CoreBaseName + ".dll");
            string runtimePath = Path.Combine(dir, RuntimeBaseName + ".dll");

            if (!File.Exists(corePath))
            {
                throw new FileNotFoundException(T(
                    $"Core assembly not found for loading: {corePath}",
                    $"Не найден файл ядра для загрузки: {corePath}"), corePath);
            }
            if (!File.Exists(runtimePath))
            {
                throw new FileNotFoundException(T(
                    $"Runtime assembly not found for loading: {runtimePath}",
                    $"Не найден файл рантайма для загрузки: {runtimePath}"), runtimePath);
            }

            byte[] coreRaw = ReadAllBytesWithRetry(corePath);
            byte[] runtimeRaw = ReadAllBytesWithRetry(runtimePath);

            string suffix = $"_hr{generation}";
            string newCoreName = CoreBaseName + suffix;
            string newRuntimeName = RuntimeBaseName + suffix;

            byte[] patchedCore = RenameAssemblyInMemory(coreRaw, newCoreName, null, null);
            byte[] patchedRuntime = RenameAssemblyInMemory(runtimeRaw, newRuntimeName, CoreBaseName, newCoreName);

            Assembly coreAsm = Assembly.Load(patchedCore);
            _loadedBySimpleName[newCoreName] = coreAsm;

            Assembly runtimeAsm = Assembly.Load(patchedRuntime);
            _loadedBySimpleName[newRuntimeName] = runtimeAsm;

            string stampSig = ReadCurrentStampSignature();
            _log?.LogInfo(T(
                $"[HotReload] Loaded generation #{generation}: {newCoreName} ({patchedCore.Length / 1024} KB) + {newRuntimeName} ({patchedRuntime.Length / 1024} KB).",
                $"[HotReload] Загружено поколение #{generation}: {newCoreName} ({patchedCore.Length / 1024} КБ) + {newRuntimeName} ({patchedRuntime.Length / 1024} КБ)."));

            return new LoadedRuntimeBundle
            {
                Generation = generation,
                CoreAssembly = coreAsm,
                RuntimeAssembly = runtimeAsm,
                StampSignature = stampSig,
                LoadedAtLocal = DateTime.Now
            };
        }

        private void EnsureAssemblyResolverInstalled()
        {
            if (_resolverInstalled) return;
            _resolverInstalled = true;
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
        }

        private Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                string simpleName = new AssemblyName(args.Name).Name;
                if (!string.IsNullOrEmpty(simpleName) && _loadedBySimpleName.TryGetValue(simpleName, out Assembly found))
                {
                    return found;
                }
            }
            catch
            {
            }
            return null;
        }

        private byte[] ReadAllBytesWithRetry(string path)
        {
            Exception lastEx = null;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var ms = new MemoryStream((int)fs.Length))
                    {
                        fs.CopyTo(ms);
                        return ms.ToArray();
                    }
                }
                catch (IOException ex)
                {
                    lastEx = ex;
                    Thread.Sleep(60);
                }
            }
            throw new IOException(T(
                $"Failed to read assembly {path} after retries.",
                $"Не удалось прочитать сборку {path} после повторных попыток."), lastEx);
        }

        private static byte[] RenameAssemblyInMemory(byte[] rawBytes, string newAssemblyName, string oldRefName, string newRefName)
        {
            using (var input = new MemoryStream(rawBytes, writable: false))
            using (var asmDef = AssemblyDefinition.ReadAssembly(input))
            {
                asmDef.Name.Name = newAssemblyName;
                asmDef.MainModule.Name = newAssemblyName + ".dll";

                if (!string.IsNullOrEmpty(oldRefName) && !string.IsNullOrEmpty(newRefName))
                {
                    foreach (AssemblyNameReference aref in asmDef.MainModule.AssemblyReferences)
                    {
                        if (string.Equals(aref.Name, oldRefName, StringComparison.OrdinalIgnoreCase))
                        {
                            aref.Name = newRefName;
                        }
                    }
                }

                using (var output = new MemoryStream(rawBytes.Length + 512))
                {
                    asmDef.Write(output);
                    return output.ToArray();
                }
            }
        }
    }
}
