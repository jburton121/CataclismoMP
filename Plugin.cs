using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace CataclismoMP;

[BepInPlugin(Id, "Cataclismo MP", Version)]
public sealed class Plugin : BasePlugin
{
    private const string Id = "cataclismomp.prototype";
    private const string Version = "0.1.0";
    internal const int NetworkProtocol = 38;
    private const string SupportedBuild = "26567702";
    private const string SupportedHash = "02FFFEBFEF67597E6011B36BEC8BAD6DEA761F341404FB777904F2ACB1E5AF75";

    public override void Load()
    {
        var harmony = new Harmony(Id);
        try
        {
            var manifest = Path.GetFullPath(Path.Combine(Paths.GameRootPath, "..", "..", "appmanifest_1422440.acf"));
            var build = File.Exists(manifest)
                ? Regex.Match(File.ReadAllText(manifest), "\"buildid\"\\s+\"(\\d+)\"").Groups[1].Value
                : "unknown";
            using var gameAssembly = File.OpenRead(Path.Combine(Paths.GameRootPath, "GameAssembly.dll"));
            using var sha256 = SHA256.Create();
            var hash = Convert.ToHexString(sha256.ComputeHash(gameAssembly));
            var loader = typeof(BasePlugin).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(BasePlugin).Assembly.GetName().Version?.ToString();
            Log.LogInfo($"Fingerprint game={build}, GameAssembly.dll SHA256={hash}, BepInEx={loader}, mod={Version}");
            if (build != SupportedBuild || hash != SupportedHash)
            {
                Log.LogWarning($"Unsupported Cataclismo fingerprint. Gameplay hooks are disabled. Expected Steam build {SupportedBuild}.");
                return;
            }

            var trace = Config.Bind("Development", "TraceGameplay", false, "Log the stock level, entity, build and move events.");
            var tracePerformance = Config.Bind("Development", "TracePerformance", false, "Log low-volume co-op frame times and snapshot cadence.");
            var orders = Config.Bind("Development", "EnableLocalOrders", false, "Read prototype move and stone-brick orders from local files in the BepInEx config directory.");
            var steamLobby = Config.Bind("Development", "EnableSteamLobby", false, "Show the Steam co-op connection test in the main menu.");
            if (trace.Value || orders.Value || steamLobby.Value)
            {
                GameHooks.Install(harmony, Log, trace.Value, orders.Value, steamLobby.Value);
                if (orders.Value)
                    AddComponent<OrderPump>();
                Log.LogInfo($"Prototype hooks active. TraceGameplay={trace.Value}, EnableLocalOrders={orders.Value}");
            }
            if (steamLobby.Value)
            {
                SkirmishSync.Install(harmony, Log);
                SkirmishOrders.Install(harmony, Log, trace.Value);
                CombatEffects.Install(harmony, Log, trace.Value);
                HorrorVisuals.Install(Log, trace.Value);
                SkirmishWorld.ConfigurePerformance(tracePerformance.Value);
                AddComponent<SteamLobby>().Configure(Log, $"{NetworkProtocol}/{build}/{hash}");
            }
        }
        catch (Exception error)
        {
            harmony.UnpatchSelf();
            Log.LogError($"Startup aborted. Gameplay hooks are disabled. {error}");
        }
    }
}
