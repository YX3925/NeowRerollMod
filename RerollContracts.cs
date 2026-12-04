using System;
using Godot;
using MegaCrit.Sts2.Core.Models.Events;

namespace NeowRerollDraft;

// These are NEW Mod interfaces. There is deliberately no invented native networking API here.
public interface IRerollBridge
{
    // All callbacks/events occur on the game's ordered main/simulation thread.
    // Emit after phase changes and global Resume so the view can re-enable without polling.
    event Action<Neow> AvailabilityChanged;

    // Register all relevant per-owner model copies, including those without local UI.
    // Register only eligible initial pages; do not replace an existing session on duplicate observations.
    void ObserveInitial(Neow model, bool isPreFinished);
    void ObserveState(Neow model);
    void ObserveCleanup(Neow model);

    // Must include protocol capability, no pending native selection, generation, and global Resume gates.
    bool CanRequest(Neow model);

    // Atomically claim a local in-flight slot BEFORE returning true. Do not directly grant relics.
    // Offline: requires a confirmed singleplayer context AND a bound native selection fence.
    // Online: request Host arbitration, then synchronized Prepare/Commit/Resume for this owner.
    bool TryRequest(Neow model);

    // Log + block this feature/transaction as appropriate. Never leave a partially committed online
    // transaction playable. Implementations must not throw from these observer/fault callbacks.
    void NotifyFault(Neow model, Exception exception);
}

public sealed record RerollUiSettings
{
    public required Key Hotkey { get; init; }
    public required bool Ctrl { get; init; }
    public required bool Alt { get; init; }
    public required bool Shift { get; init; }
    public required bool Meta { get; init; }
    public required bool ShowButton { get; init; }
    public required string ButtonText { get; init; }
    public required Control.LayoutPreset ButtonAnchor { get; init; }
    public required float ButtonOffsetX { get; init; }
    public required float ButtonOffsetY { get; init; }
    public required float ButtonMinWidth { get; init; }
    public required float ButtonMinHeight { get; init; }
}

public static class NeowRerollRuntime
{
    public static IRerollBridge? Bridge { get; private set; }
    public static RerollUiSettings? Ui { get; private set; }

    // Call in the existing Mod initializer before installing these Harmony patches.
    // Binding/config errors must be logged by that initializer; do not install on failure.
    public static void Configure(IRerollBridge bridge, RerollUiSettings ui)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(ui);
        if (Bridge is not null) throw new InvalidOperationException("Reroll already configured.");
        if (string.IsNullOrWhiteSpace(ui.ButtonText) || ui.ButtonMinWidth <= 0 ||
            ui.ButtonMinHeight <= 0 || !float.IsFinite(ui.ButtonMinWidth) ||
            !float.IsFinite(ui.ButtonMinHeight) || !float.IsFinite(ui.ButtonOffsetX) ||
            !float.IsFinite(ui.ButtonOffsetY) || !Enum.IsDefined(ui.Hotkey) ||
            !Enum.IsDefined(ui.ButtonAnchor))
            throw new ArgumentException("Invalid reroll UI configuration.");
        NeowNative.Validate();
        Ui = ui;
        Bridge = bridge;
    }
}
