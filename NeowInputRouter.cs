// Plain managed input router attached to NAncientEventLayout without custom Godot Node virtual callbacks.
using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace NeowRerollDraft;

public enum RerollBlockReason
{
    None, NoModel, OwnerMissing, Finished, NotLocalOwner, FeatureFaulted,
    UnsupportedContext, SessionMissing, ChoiceAlreadySubmitted, Busy,
    LimitReached, InitialPageChanged, LayoutNotReady, LayoutHidden,
    InactiveRoom, OtherScreenActive, TextEntryFocused, InputAlreadyHandled,
    SettingsUnavailable
}

internal static class NeowInputRouter
{
    private enum ViewStage { Dialogue, Options, Refreshing, Reflowed, ChoiceSubmitted, Finished, Detached, Faulted }

    private static readonly ConditionalWeakTable<NAncientEventLayout, Context> Contexts = new();
    private static readonly Func<NAncientEventLayout, bool> IsLastDialogueLine =
        (AccessTools.PropertyGetter(typeof(NAncientEventLayout), "IsDialogueOnLastLine")
         ?? throw new MissingMethodException(typeof(NAncientEventLayout).FullName, "get_IsDialogueOnLastLine"))
        .CreateDelegate<Func<NAncientEventLayout, bool>>();
    private static readonly Action<NAncientEventLayout, int> ReflowOptions =
        (AccessTools.DeclaredMethod(typeof(NAncientEventLayout), "SetDialogueLineAndAnimate", new[] { typeof(int) })
         ?? throw new MissingMethodException(typeof(NAncientEventLayout).FullName, "SetDialogueLineAndAnimate"))
        .CreateDelegate<Action<NAncientEventLayout, int>>();

    internal static void ValidateBindings()
    {
        _ = IsLastDialogueLine;
        _ = ReflowOptions;
    }

    internal static void LogStartup(Harmony harmony)
    {
        var input = AccessTools.DeclaredMethod(typeof(NEventLayout), nameof(NEventLayout._Input),
            new[] { typeof(InputEvent) }) ?? throw new MissingMethodException("NEventLayout._Input");
        var info = Harmony.GetPatchInfo(input);
        if (info is null || !info.Postfixes.Any(p => p.owner == harmony.Id))
            throw new InvalidOperationException("Native input postfix was not installed.");
        var settings = NeowRerollRuntime.Ui ?? throw new InvalidOperationException("UI settings missing.");
        Log.Info($"[NeowRerollMod] input-route=NEventLayout._Input/postfix, " +
            $"key={settings.Hotkey}, ctrl={settings.Ctrl}, alt={settings.Alt}, " +
            $"shift={settings.Shift}, meta={settings.Meta}, button={settings.ShowButton}, " +
            $"module={typeof(NeowInputRouter).Module.ModuleVersionId}");
        Log.Info($"[NeowRerollMod] input-patch-owners={string.Join(",", info.Owners)}");
    }

    internal static void Attach(NAncientEventLayout layout)
    {
        if (Contexts.TryGetValue(layout, out var existing)) { existing.Refresh(); return; }
        Neow? model = NeowNative.GetNeow(layout);
        if (model?.Owner is null || !LocalContext.IsMe(model.Owner)) return;
        if (NeowRerollRuntime.Bridge is not LocalRerollBridge bridge || NeowRerollRuntime.Ui is not { } settings)
        {
            Log.Warn("[NeowRerollMod] layout-bind rejected: local bridge/settings unavailable.");
            return;
        }
        var context = new Context(layout, model, bridge, settings);
        Contexts.Add(layout, context);
        try
        {
            context.Initialize(); // Direct CLR call; never waits for a Mod _Ready override.
        }
        catch (Exception exception)
        {
            Contexts.Remove(layout);
            context.Dispose();
            bridge.NotifyFault(model, exception);
            return;
        }
        Log.Info($"[NeowRerollMod] layout-bound: event={model.Id.Entry}, " +
            $"options={model.CurrentOptions.Count}, inputProcessing={layout.IsProcessingInput()}, " +
            $"gate={bridge.GetRequestBlockReason(model)}");
    }

    internal static void Handle(NEventLayout nativeLayout, InputEvent input)
    {
        // Fast rejection before any logging, reflection or collection creation on mouse-motion input.
        if (nativeLayout is not NAncientEventLayout layout || input is not InputEventKey key) return;
        if (Contexts.TryGetValue(layout, out var context)) context.LogInputAliveOnce();
        var settings = NeowRerollRuntime.Ui;
        if (settings is null || !key.Pressed || key.Echo ||
            (key.PhysicalKeycode != settings.Hotkey && key.Keycode != settings.Hotkey) ||
            key.CtrlPressed != settings.Ctrl || key.AltPressed != settings.Alt ||
            key.ShiftPressed != settings.Shift || key.MetaPressed != settings.Meta) return;

        // Log BEFORE gates. This distinguishes missing dispatch from an expected rejection.
        Log.Info($"[NeowRerollMod] hotkey-seen: physical={key.PhysicalKeycode}, logical={key.Keycode}");
        if (context is null)
        {
            Log.Info("[NeowRerollMod] request-rejected: LayoutNotReady");
            return;
        }
        // The request runs synchronously on this input callback's thread.
        // A business rejection is still handled while this event is in its eligible screen.
        if (context.TryHandleHotkey()) layout.GetViewport().SetInputAsHandled();
    }

    internal static void ObserveDialogue(NAncientEventLayout layout)
    {
        if (Contexts.TryGetValue(layout, out var context)) context.ObserveDialogue();
    }

    internal static void AfterNativeRefresh(NEventRoom room, EventModel model)
    {
        if (room.Layout is NAncientEventLayout layout && Contexts.TryGetValue(layout, out var context))
            context.AfterNativeRefresh(model);
    }

    internal static void MarkChoiceSubmitted(NAncientEventLayout layout)
    {
        if (Contexts.TryGetValue(layout, out var context)) context.MarkChoiceSubmitted();
    }

    internal static void Detach(NAncientEventLayout layout)
    {
        if (!Contexts.TryGetValue(layout, out var context)) return;
        Contexts.Remove(layout);
        context.Dispose();
    }

    private sealed class Context : IDisposable
    {
        private readonly NAncientEventLayout _layout;
        private readonly Neow _model;
        private readonly LocalRerollBridge _bridge;
        private readonly RerollUiSettings _settings;
        private ViewStage _stage;
        private Button? _button;
        private bool _inputAliveLogged; // Diagnostic counter only, not gameplay state.

        internal Context(NAncientEventLayout layout, Neow model, LocalRerollBridge bridge, RerollUiSettings settings)
        {
            _layout = layout;
            _model = model;
            _bridge = bridge;
            _settings = settings;
            _stage = IsLastDialogueLine(layout) ? ViewStage.Options : ViewStage.Dialogue;
        }

        internal void Initialize()
        {
            // Button is a built-in Godot type. The handler is a CLR delegate, not a virtual callback.
            if (_settings.ShowButton)
            {
                _button = new Button
                {
                    Text = _settings.ButtonText,
                    FocusMode = Control.FocusModeEnum.None,
                    CustomMinimumSize = new Vector2(_settings.ButtonMinWidth, _settings.ButtonMinHeight)
                };
                _layout.AddChild(_button);
                _button.SetAnchorsAndOffsetsPreset(_settings.ButtonAnchor);
                _button.Position = new Vector2(_settings.ButtonOffsetX, _settings.ButtonOffsetY);
                _button.Pressed += OnButtonPressed;
            }
            _model.StateChanged += OnModelChanged;
            _bridge.AvailabilityChanged += OnAvailabilityChanged;
            ActiveScreenContext.Instance.Updated += Refresh;
            Refresh();
        }

        internal void LogInputAliveOnce()
        {
            if (_inputAliveLogged) return;
            _inputAliveLogged = true;
            Log.Info("[NeowRerollMod] native-input-hook-alive");
        }

        private RerollBlockReason ScreenGate()
        {
            if (_stage == ViewStage.Detached) return RerollBlockReason.LayoutNotReady;
            if (!GodotObject.IsInstanceValid(_layout) || !_layout.IsInsideTree() || !_layout.IsVisibleInTree())
                return RerollBlockReason.LayoutHidden;
            var room = NEventRoom.Instance;
            if (room is null || !ReferenceEquals(room.Layout, _layout) ||
                !ReferenceEquals(NeowNative.GetNeow(_layout), _model)) return RerollBlockReason.InactiveRoom;
            if (!ActiveScreenContext.Instance.IsCurrent(room)) return RerollBlockReason.OtherScreenActive;
            if (_layout.GetViewport().GuiGetFocusOwner() is LineEdit or TextEdit)
                return RerollBlockReason.TextEntryFocused;
            return RerollBlockReason.None;
        }

        private RerollBlockReason BusinessGate()
        {
            if (NeowMeasuredReflow.IsPending(_layout))
                return RerollBlockReason.Busy;
            if (_stage is ViewStage.Refreshing or ViewStage.Reflowed) return RerollBlockReason.Busy;
            if (_stage == ViewStage.ChoiceSubmitted) return RerollBlockReason.ChoiceAlreadySubmitted;
            if (_stage == ViewStage.Finished) return RerollBlockReason.Finished;
            if (_stage == ViewStage.Faulted) return RerollBlockReason.FeatureFaulted;
            // Dialogue and Options are both valid. No focus-control or animation requirement.
            return _bridge.GetRequestBlockReason(_model);
        }

        internal bool TryHandleHotkey()
        {
            var reason = ScreenGate();
            if (reason != RerollBlockReason.None)
            {
                Log.Info($"[NeowRerollMod] request-ignored: {reason}");
                return false; // Do not steal text or another screen's key.
            }
            if (_layout.GetViewport().IsInputHandled())
            {
                Log.Info("[NeowRerollMod] request-ignored: InputAlreadyHandled");
                return false;
            }
            ExecuteRequest();
            return true;
        }

        private void OnButtonPressed()
        {
            if (ScreenGate() == RerollBlockReason.None) ExecuteRequest();
        }

        private void ExecuteRequest()
        {
            var reason = BusinessGate();
            if (reason != RerollBlockReason.None)
            {
                Log.Info($"[NeowRerollMod] request-rejected: {reason}");
                return;
            }
            _stage = ViewStage.Refreshing;
            Refresh();
            try
            {
                if (_bridge.TryRequest(_model))
                {
                    if (_stage != ViewStage.Reflowed)
                        throw new InvalidOperationException("Native event UI did not finish the expected reroll refresh.");
                    _stage = ViewStage.Options;
                    Log.Info("[NeowRerollMod] reroll-complete");
                }
                else
                {
                    reason = _bridge.GetRequestBlockReason(_model);
                    _stage = reason switch
                    {
                        RerollBlockReason.FeatureFaulted => ViewStage.Faulted,
                        RerollBlockReason.Finished => ViewStage.Finished,
                        RerollBlockReason.ChoiceAlreadySubmitted => ViewStage.ChoiceSubmitted,
                        _ => IsLastDialogueLine(_layout) ? ViewStage.Options : ViewStage.Dialogue
                    };
                    Log.Info($"[NeowRerollMod] request-rejected-after-submit: {reason}");
                }
            }
            catch (Exception exception)
            {
                _stage = ViewStage.Faulted;
                _bridge.NotifyFault(_model, exception);
            }
            Refresh();
        }

        internal void AfterNativeRefresh(EventModel model)
        {
            if (!ReferenceEquals(model, _model) ||
                _stage != ViewStage.Refreshing || _model.IsFinished) return;

            _stage = ViewStage.Reflowed;
            ReflowOptions(_layout, 0);
            NeowMeasuredReflow.Schedule(_layout, Refresh);
        }

        internal void ObserveDialogue()
        {
            if (_stage is ViewStage.Dialogue or ViewStage.Options)
                _stage = IsLastDialogueLine(_layout) ? ViewStage.Options : ViewStage.Dialogue;
            Refresh();
        }

        internal void MarkChoiceSubmitted()
        {
            _stage = ViewStage.ChoiceSubmitted;
            Refresh();
        }

        private void OnModelChanged(EventModel _)
        {
            if (_model.IsFinished) _stage = ViewStage.Finished;
            Refresh();
        }

        private void OnAvailabilityChanged(Neow model)
        {
            if (ReferenceEquals(model, _model)) Refresh();
        }

        internal void Refresh()
        {
            if (_button is not null && GodotObject.IsInstanceValid(_button))
                _button.Disabled = ScreenGate() != RerollBlockReason.None || BusinessGate() != RerollBlockReason.None;
        }

        public void Dispose()
        {
            if (_stage == ViewStage.Detached) return;
            _stage = ViewStage.Detached;
            _model.StateChanged -= OnModelChanged;
            _bridge.AvailabilityChanged -= OnAvailabilityChanged;
            ActiveScreenContext.Instance.Updated -= Refresh;
            if (_button is not null && GodotObject.IsInstanceValid(_button))
            {
                _button.Pressed -= OnButtonPressed;
                _button.Disabled = true;
                _button.QueueFree();
            }
            _button = null;
        }
    }
}
