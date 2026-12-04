using System;
using Godot;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Events;

namespace NeowRerollDraft;

public enum RerollBlockReason
{
    None,
    NoModel,
    OwnerMissing,
    Finished,
    NotLocalOwner,
    FeatureFaulted,
    UnsupportedContext,
    SessionMissing,
    ChoiceAlreadySubmitted,
    Busy,
    LimitReached,
    InitialPageChanged,
    LayoutNotReady,
    LayoutHidden,
    InactiveRoom,
    OtherScreenActive,
    TextEntryFocused,
    InputAlreadyHandled,
    SettingsUnavailable,
    AwaitingVisitReady,
    AwaitingResume,
    MultiplayerUnavailable,
    ProtocolIncompatible
}

// Synchronous single-call click ticket bound to one OptionButtonClicked -> ChooseLocalOption call stack.
public sealed class LocalChoiceTicket
{
    public EventSynchronizer? Synchronizer { get; }
    public Neow Model { get; }
    public ulong Generation { get; }
    public EventOption Option { get; }
    public int Index { get; }
    public bool IsMultiplayer { get; }
    public bool Consumed { get; internal set; }

    public LocalChoiceTicket(
        EventSynchronizer? synchronizer,
        Neow model,
        ulong generation,
        EventOption option,
        int index,
        bool isMultiplayer)
    {
        Synchronizer = synchronizer;
        Model = model;
        Generation = generation;
        Option = option;
        Index = index;
        IsMultiplayer = isMultiplayer;
    }
}

// These are NEW Mod interfaces. There is deliberately no invented native networking API here.
public interface IRerollBridge
{
    // All callbacks/events occur on the game's ordered main/simulation thread.
    // Emit after phase changes and global Resume so the view can re-enable without polling.
    event Action<Neow>? AvailabilityChanged;

    // Register all relevant per-owner model copies, including those without local UI.
    // Register only eligible initial pages; do not replace an existing session on duplicate observations.
    void ObserveInitial(Neow model, bool isPreFinished);
    void ObserveState(Neow model);
    void ObserveCleanup(Neow model);

    // Must include protocol capability, no pending native selection, generation, and global Resume gates.
    bool CanRequest(Neow model);
    RerollBlockReason GetRequestBlockReason(Neow? model);

    // True when a committed or in-flight asynchronous multiplayer transaction is still awaiting global Resume.
    bool IsAwaitingProtocolResume(Neow model);

    // True when this model is currently governed by an asynchronous multiplayer reroll scope (not synchronous SP).
    bool IsAsyncMultiplayerModel(Neow model);

    // Atomically claim a local in-flight slot BEFORE returning true. Do not directly grant relics.
    // Offline: requires a confirmed singleplayer context AND a bound native selection fence.
    // Online: request Host arbitration, then synchronized Prepare/Commit/Resume for this owner.
    bool TryRequest(Neow model);

    // Pre-clear UI option click gate invoked from NEventRoom.OptionButtonClicked Prefix.
    // Returns false to block native OptionButtonClicked; sets ticket when controlled and allowed.
    bool TryPrepareUiChoice(Neow model, EventOption option, int index, NAncientEventLayout layout, out LocalChoiceTicket? ticket);

    // Finalizer hook for NEventRoom.OptionButtonClicked to clean up and fault on unconsumed MP tickets.
    void FinalizeUiChoice(LocalChoiceTicket? ticket, Exception? nativeException);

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
    internal static MultiplayerRerollBridge? MultiplayerBridge { get; private set; }

    // Call in the existing Mod initializer before installing these Harmony patches.
    // Binding/config errors must be logged by that initializer; do not install on failure.
    public static void Configure(IRerollBridge bridge, RerollUiSettings ui) =>
        ConfigureInternal(bridge, ui, multiplayerBridge: null);

    internal static void Configure(IRerollBridge bridge, RerollUiSettings ui, MultiplayerRerollBridge? multiplayerBridge) =>
        ConfigureInternal(bridge, ui, multiplayerBridge);

    private static void ConfigureInternal(IRerollBridge bridge, RerollUiSettings ui, MultiplayerRerollBridge? multiplayerBridge)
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
        MultiplayerBridge = multiplayerBridge;
    }
}
