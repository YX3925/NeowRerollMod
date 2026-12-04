using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace NeowRerollDraft;

[ModInitializer(nameof(Init))]
public static class ModEntry
{
    public const string HarmonyId = "NeowRerollMod";
    private static bool _initialized;

    public static void Init()
    {
        if (_initialized)
        {
            Log.Warn("[NeowRerollMod] Already initialized; ignoring duplicate Init invocation.");
            return;
        }

        try
        {
            Log.Info("[NeowRerollMod] Initializing Neow Reroll Mod (MVP Singleplayer)...");

            // 1. Read and parse settings
            ModConfig config = LoadSettings();

            // 2. Build UI settings (default showButton = false, hotkey = R)
            RerollUiSettings uiSettings = BuildUiSettings(config.Ui);

            // 3. Instantiate LocalRerollBridge
            string seedDomain = config.Seed?.Domain ?? "NeowRerollDraft/standard-options";
            int algorithmVersion = config.Seed?.AlgorithmVersion ?? 1;
            ulong? maxRerolls = config.Rules?.MaxRerolls;

            var bridge = new LocalRerollBridge(seedDomain, algorithmVersion, maxRerolls);

            // 4. Bind bridge and UI settings to NeowRerollRuntime (performs NeowNative.Validate())
            NeowInputRouter.ValidateBindings();
            NeowRerollRuntime.Configure(bridge, uiSettings);

            var layoutCfg = config.Layout ?? new LayoutConfig();
            NeowMeasuredReflow.Configure(new NeowReflowSettings(
                layoutCfg.BottomGap,
                layoutCfg.Tolerance,
                layoutCfg.StableSamples,
                layoutCfg.MaxSamples));

            // 5. Mount Harmony patches
            var harmony = new Harmony(HarmonyId);
            harmony.PatchAll(Assembly.GetExecutingAssembly());
            NeowInputRouter.LogStartup(harmony);

            _initialized = true;
            Log.Info("[NeowRerollMod] Neow Reroll Mod successfully initialized and Harmony patches applied.");
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] Initialization failed: {ex}");
            throw;
        }
    }

    private static ModConfig LoadSettings()
    {
        string? assemblyDir = null;
        try
        {
            assemblyDir = Path.GetDirectoryName(typeof(ModEntry).Assembly.Location);
        }
        catch
        {
            // Fall back if location is unavailable
        }

        string[] candidatePaths =
        {
            !string.IsNullOrEmpty(assemblyDir) ? Path.Combine(assemblyDir, "settings.json") : "",
            !string.IsNullOrEmpty(assemblyDir) ? Path.Combine(assemblyDir, "settings.example.json") : "",
            Path.Combine(AppContext.BaseDirectory, "settings.json"),
            Path.Combine(AppContext.BaseDirectory, "settings.example.json"),
            "settings.json",
            "settings.example.json"
        };

        foreach (string path in candidatePaths)
        {
            if (string.IsNullOrEmpty(path)) continue;

            try
            {
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    var options = new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        ReadCommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    };
                    var config = JsonSerializer.Deserialize<ModConfig>(json, options);
                    if (config != null)
                    {
                        Log.Info($"[NeowRerollMod] Successfully loaded configuration from '{path}'.");
                        return config;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[NeowRerollMod] Could not read/parse configuration at '{path}': {ex.Message}. Falling back.");
            }
        }

        Log.Info("[NeowRerollMod] No external configuration file found. Using default MVP settings.");
        return new ModConfig();
    }

    private static RerollUiSettings BuildUiSettings(UiConfig? ui)
    {
        ui ??= new UiConfig();

        Key hotkey = Key.R;
        if (!string.IsNullOrWhiteSpace(ui.Hotkey) &&
            Enum.TryParse<Key>(ui.Hotkey, true, out var parsedKey) &&
            Enum.IsDefined(parsedKey))
        {
            hotkey = parsedKey;
        }

        Control.LayoutPreset anchor = Control.LayoutPreset.TopRight;
        if (!string.IsNullOrWhiteSpace(ui.ButtonAnchor) &&
            Enum.TryParse<Control.LayoutPreset>(ui.ButtonAnchor, true, out var parsedAnchor) &&
            Enum.IsDefined(parsedAnchor))
        {
            anchor = parsedAnchor;
        }

        return new RerollUiSettings
        {
            Hotkey = hotkey,
            Ctrl = ui.Ctrl,
            Alt = ui.Alt,
            Shift = ui.Shift,
            Meta = ui.Meta,
            // Constraint: 首版默认禁用屏幕按钮（showButton = false），只启用键盘快捷键（默认 R 键）
            ShowButton = ui.ShowButton,
            ButtonText = !string.IsNullOrWhiteSpace(ui.ButtonText) ? ui.ButtonText : "刷新涅奥选项",
            ButtonAnchor = anchor,
            ButtonOffsetX = ui.ButtonOffsetX,
            ButtonOffsetY = ui.ButtonOffsetY,
            ButtonMinWidth = ui.ButtonMinWidth > 0 ? ui.ButtonMinWidth : 210f,
            ButtonMinHeight = ui.ButtonMinHeight > 0 ? ui.ButtonMinHeight : 44f
        };
    }
}

public sealed class ModConfig
{
    public int SchemaVersion { get; set; } = 1;
    public SeedConfig? Seed { get; set; } = new();
    public RulesConfig? Rules { get; set; } = new();
    public UiConfig? Ui { get; set; } = new();
    public LayoutConfig Layout { get; set; } = new();
}

public sealed class LayoutConfig
{
    public float BottomGap { get; set; } = 12f;
    public float Tolerance { get; set; } = 0.5f;
    public int StableSamples { get; set; } = 2;
    public int MaxSamples { get; set; } = 12;
}

public sealed class SeedConfig
{
    public string Domain { get; set; } = "NeowRerollDraft/standard-options";
    public int AlgorithmVersion { get; set; } = 1;
}

public sealed class RulesConfig
{
    public ulong? MaxRerolls { get; set; }
    public bool AllowModifierRuns { get; set; } = false;
    public bool AllowDebugOverride { get; set; } = false;
}

public sealed class UiConfig
{
    public string Hotkey { get; set; } = "R";
    public bool Ctrl { get; set; } = false;
    public bool Alt { get; set; } = false;
    public bool Shift { get; set; } = false;
    public bool Meta { get; set; } = false;
    public bool ShowButton { get; set; } = false;
    public string ButtonText { get; set; } = "刷新涅奥选项";
    public string ButtonAnchor { get; set; } = "TopRight";
    public float ButtonOffsetX { get; set; } = -240f;
    public float ButtonOffsetY { get; set; } = 24f;
    public float ButtonMinWidth { get; set; } = 210f;
    public float ButtonMinHeight { get; set; } = 44f;
}
