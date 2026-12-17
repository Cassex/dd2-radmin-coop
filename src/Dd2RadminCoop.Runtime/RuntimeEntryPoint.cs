using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;

namespace Dd2RadminCoop.Plugin
{
    /// <summary>
    /// Entry point invoked via reflection by the thin static Bootstrapper (Dd2RadminCoop.Plugin.dll)
    /// whenever the initial generation or a hot-reloaded generation of Dd2RadminCoop.Runtime.dll starts.
    /// </summary>
    public static class RuntimeEntryPoint
    {
        public static Dictionary<string, object> Create(
            ManualLogSource logger,
            ConfigFile config,
            Dictionary<string, object> hostServices,
            Dictionary<string, object> carryover)
        {
            var runtime = new Dd2RadminCoopRuntime(logger, config, hostServices, carryover);
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["TickFrame"] = new Action(runtime.TickFrame),
                ["OnGui"] = new Action(runtime.DrawOnGui),
                ["OnApplicationQuit"] = new Action<string>(runtime.ShutdownGracefully),
                ["ShutdownForHotReload"] = new Func<Dictionary<string, object>>(runtime.ShutdownForHotReload)
            };
        }
    }
}
