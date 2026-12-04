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

internal static class NeowInputRouter
{
    private enum ViewStage { Dialogue, Options, Refreshing, Reflowed, ChoiceSubmitted, Finished, Detached, Faulted }
    private enum ReflowDiagnosticState { None, Pending, SettledWithinBounds, SettledFailedOrClipped, ExitedPendingWithoutCallback }

    private static readonly ConditionalWeakTable<NAncientEventLayout, Context> Contexts = new();
    private static readonly System.Reflection.FieldInfo? HostContainerField =
        AccessTools.DeclaredField(typeof(NAncientEventLayout), "_contentContainer");
    private static readonly System.Reflection.FieldInfo? OptionsContainerField =
        AccessTools.DeclaredField(typeof(NEventLayout), "_optionsContainer");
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
        if (NeowRerollRuntime.Bridge is not { } bridge || NeowRerollRuntime.Ui is not { } settings)
        {
            Log.Warn("[NeowRerollMod] layout-bind rejected: bridge/settings unavailable.");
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
        // The request runs synchronously on this input callback's thread (SP commits inline; MP submits request).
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
        private readonly IRerollBridge _bridge;
        private readonly RerollUiSettings _settings;
        private ViewStage _stage;
        private ReflowDiagnosticState _reflowDiag = ReflowDiagnosticState.None;
        private Button? _button;
        private bool _inputAliveLogged; // Diagnostic counter only, not gameplay state.

        internal Context(NAncientEventLayout layout, Neow model, IRerollBridge bridge, RerollUiSettings settings)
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

            bool isAsyncMp = _bridge.IsAsyncMultiplayerModel(_model);
            _stage = ViewStage.Refreshing;
            Refresh();
            try
            {
                if (_bridge.TryRequest(_model))
                {
                    if (!isAsyncMp)
                    {
                        // Singleplayer bridge commits synchronously before returning true.
                        if (_stage != ViewStage.Reflowed)
                            throw new InvalidOperationException("Native event UI did not finish the expected reroll refresh.");
                        TryCompleteRefresh();
                    }
                    else
                    {
                        // Multiplayer bridge stays in Refreshing until Commit triggers AfterNativeRefresh,
                        // then waits for both measured reflow completion and protocol Resume (in either order).
                        TryCompleteRefresh();
                    }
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
            if (_stage == ViewStage.Detached || !ReferenceEquals(model, _model) ||
                _stage != ViewStage.Refreshing || _model.IsFinished) return;

            _stage = ViewStage.Reflowed;
            _reflowDiag = ReflowDiagnosticState.Pending;
            ReflowOptions(_layout, 0);
            NeowMeasuredReflow.Schedule(_layout, OnReflowSettled);
            TryCompleteRefresh();
        }

        internal void ObserveDialogue()
        {
            if (_stage is ViewStage.Dialogue or ViewStage.Options)
                _stage = IsLastDialogueLine(_layout) ? ViewStage.Options : ViewStage.Dialogue;
            Refresh();
        }

        internal void MarkChoiceSubmitted()
        {
            if (_stage == ViewStage.Detached) return;
            _stage = ViewStage.ChoiceSubmitted;
            Refresh();
        }

        private void OnReflowSettled()
        {
            if (_stage == ViewStage.Detached) return;
            _reflowDiag = EvaluateSettledLayoutBounds(_layout)
                ? ReflowDiagnosticState.SettledWithinBounds
                : ReflowDiagnosticState.SettledFailedOrClipped;
            TryCompleteRefresh();
            Refresh();
        }

        private void OnModelChanged(EventModel _)
        {
            if (_stage == ViewStage.Detached) return;
            if (_model.IsFinished) _stage = ViewStage.Finished;
            Refresh();
        }

        private void OnAvailabilityChanged(Neow model)
        {
            if (_stage == ViewStage.Detached || !ReferenceEquals(model, _model)) return;

            RerollBlockReason block = _bridge.GetRequestBlockReason(_model);
            if (block == RerollBlockReason.FeatureFaulted)
                _stage = ViewStage.Faulted;
            else if (block == RerollBlockReason.Finished)
                _stage = ViewStage.Finished;
            else if (block == RerollBlockReason.ChoiceAlreadySubmitted)
                _stage = ViewStage.ChoiceSubmitted;
            else
                TryCompleteRefresh();

            Refresh();
        }

        private void TryCompleteRefresh()
        {
            if (_stage != ViewStage.Reflowed) return;
            if (!GodotObject.IsInstanceValid(_layout) || !_layout.IsInsideTree()) return;
            if (NeowMeasuredReflow.IsPending(_layout)) return;
            if (_bridge.IsAwaitingProtocolResume(_model)) return;

            if (_reflowDiag == ReflowDiagnosticState.Pending)
                _reflowDiag = ReflowDiagnosticState.ExitedPendingWithoutCallback;

            _stage = ViewStage.Options;
            switch (_reflowDiag)
            {
                case ReflowDiagnosticState.SettledWithinBounds:
                    Log.Info("[NeowRerollMod] reroll-complete: reflow=complete (options within visible bounds; verify measured-reflow complete log)");
                    break;
                case ReflowDiagnosticState.SettledFailedOrClipped:
                    Log.Warn("[NeowRerollMod] reroll-unlocked-after-reflow-failed: reflow=failed-or-clipped (see measured-reflow failed log; safe retry/exit preserved)");
                    break;
                default:
                    Log.Warn("[NeowRerollMod] reroll-unlocked-after-reflow-exit-pending: reflow=exited-pending-without-callback (safe retry/exit preserved)");
                    break;
            }
            _reflowDiag = ReflowDiagnosticState.None;
        }

        private static bool EvaluateSettledLayoutBounds(NAncientEventLayout layout)
        {
            try
            {
                if (!GodotObject.IsInstanceValid(layout) || !layout.IsInsideTree())
                    return false;
                if (HostContainerField?.GetValue(layout) is not Control host ||
                    OptionsContainerField?.GetValue(layout) is not Container options ||
                    !GodotObject.IsInstanceValid(host) || !GodotObject.IsInstanceValid(options) ||
                    !options.IsInsideTree())
                    return false;

                Rect2 visibleArea = new Rect2(Vector2.Zero, host.Size);
                Transform2D hostXform = host.GetGlobalTransformWithCanvas();
                Rect2 area = TransformRect(hostXform, visibleArea).Intersection(host.GetViewport().GetVisibleRect());
                for (Node? node = host.GetParent(); node is not null; node = node.GetParent())
                {
                    if (node is Control clip && clip.ClipContents)
                        area = area.Intersection(TransformRect(clip.GetGlobalTransformWithCanvas(), new Rect2(Vector2.Zero, clip.Size)));
                }

                int visibleChildren = 0;
                for (int i = 0; i < options.GetChildCount(); i++)
                {
                    if (options.GetChild(i) is not Control child || !child.Visible) continue;
                    visibleChildren++;
                    if (child.FocusMode != Control.FocusModeEnum.All) return false;
                    Rect2 childRect = TransformRect(child.GetGlobalTransformWithCanvas(), new Rect2(Vector2.Zero, child.Size));
                    if (childRect.Size.X <= 0 || childRect.Size.Y <= 0) return false;
                    if (childRect.End.Y > area.End.Y + 1.0f || childRect.Position.Y < area.Position.Y - 1.0f) return false;
                }
                return visibleChildren > 0;
            }
            catch
            {
                return false;
            }
        }

        private static Rect2 TransformRect(Transform2D transform, Rect2 rect)
        {
            Vector2 a = transform * rect.Position;
            Vector2 b = transform * new Vector2(rect.End.X, rect.Position.Y);
            Vector2 c = transform * rect.End;
            Vector2 d = transform * new Vector2(rect.Position.X, rect.End.Y);
            float left = MathF.Min(MathF.Min(a.X, b.X), MathF.Min(c.X, d.X));
            float right = MathF.Max(MathF.Max(a.X, b.X), MathF.Max(c.X, d.X));
            float top = MathF.Min(MathF.Min(a.Y, b.Y), MathF.Min(c.Y, d.Y));
            float bottom = MathF.Max(MathF.Max(a.Y, b.Y), MathF.Max(c.Y, d.Y));
            return new Rect2(left, top, right - left, bottom - top);
        }

        internal void Refresh()
        {
            if (_stage == ViewStage.Detached) return;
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
