using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Events;

namespace NeowRerollDraft;

// NEW Mod-owned helper. No custom Node virtual methods or generated script bindings.
public sealed record NeowReflowSettings(
    float BottomGap, float Tolerance, int StableSamples, int MaxSamples);

internal static class NeowMeasuredReflow
{
    private static readonly ConditionalWeakTable<NAncientEventLayout, Job> Jobs = new();
    private static readonly FieldInfo ContentField = Field(typeof(NAncientEventLayout), "_content");
    private static readonly FieldInfo HostField = Field(typeof(NAncientEventLayout), "_contentContainer");
    private static readonly FieldInfo OptionsField = Field(typeof(NEventLayout), "_optionsContainer");
    private static readonly FieldInfo TweenField = Field(typeof(NAncientEventLayout), "_contentTween");
    private static NeowReflowSettings? _settings;

    internal static void Configure(NeowReflowSettings settings)
    {
        if (!float.IsFinite(settings.BottomGap) || settings.BottomGap < 0 ||
            !float.IsFinite(settings.Tolerance) || settings.Tolerance <= 0 ||
            settings.StableSamples < 2 || settings.MaxSamples < settings.StableSamples)
            throw new ArgumentException("Invalid Neow reflow settings.");
        _settings = settings;
    }

    internal static bool IsPending(NAncientEventLayout layout) => Jobs.TryGetValue(layout, out _);

    // Call immediately AFTER native SetDialogueLineAndAnimate(0), not instead of it.
    internal static void Schedule(NAncientEventLayout layout, Action? onSettled = null)
    {
        Cancel(layout); // A newer reroll owns the only pending callback for this layout.
        var settings = _settings ?? throw new InvalidOperationException("Neow reflow not configured.");
        var content = (Control)(ContentField.GetValue(layout) ?? throw new InvalidOperationException("Missing _content"));
        var host = (Control)(HostField.GetValue(layout) ?? throw new InvalidOperationException("Missing _contentContainer"));
        var options = (Container)(OptionsField.GetValue(layout) ?? throw new InvalidOperationException("Missing _optionsContainer"));
        if (!host.IsAncestorOf(content) || !content.IsAncestorOf(options))
            throw new InvalidOperationException("Unexpected Neow content hierarchy.");
        if (content.GetParent() is not CanvasItem parent)
            throw new InvalidOperationException("Neow content has no CanvasItem parent.");

        // Kill rather than finish the positional tween: its target was measured before deferred layout.
        // Native method already performed hitbox/fake-next/button setup synchronously.
        if (TweenField.GetValue(layout) is Tween tween && GodotObject.IsInstanceValid(tween)) tween.Kill();
        TweenField.SetValue(layout, null);
        var job = new Job(layout, content, host, options, parent, settings, onSettled);
        Jobs.Add(layout, job);
        job.Start();
    }

    internal static void Cancel(NAncientEventLayout layout)
    {
        if (!Jobs.TryGetValue(layout, out var job)) return;
        Jobs.Remove(layout);
        job.Stop();
    }

    private static FieldInfo Field(Type owner, string name) =>
        AccessTools.DeclaredField(owner, name) ?? throw new MissingFieldException(owner.FullName, name);

    private sealed class Job
    {
        private readonly NAncientEventLayout _layout;
        private readonly Control _content, _host;
        private readonly Container _options;
        private readonly CanvasItem _parent;
        private readonly NeowReflowSettings _settings;
        private readonly Action? _onSettled;
        private int _samples, _stable;
        private Rect2 _lastRows, _lastArea;
        private float _lastWidth;
        private enum Phase { Waiting, Measuring, Stopped }
        private Phase _phase;

        internal Job(NAncientEventLayout layout, Control content, Control host,
            Container options, CanvasItem parent, NeowReflowSettings settings, Action? onSettled)
        { _layout = layout; _content = content; _host = host; _options = options; _parent = parent; _settings = settings; _onSettled=onSettled; }

        internal void Start()
        {
            _phase = Phase.Waiting;
            _options.QueueSort();
            if (_content is Container box) box.QueueSort();
            RenderingServer.FramePreDraw += Measure;
        }

        internal void Stop()
        {
            if (_phase == Phase.Stopped) return;
            _phase = Phase.Stopped;
            RenderingServer.FramePreDraw -= Measure;
        }

        private void Measure()
        {
            if (_phase == Phase.Stopped) return;
            try
            {
                if (!GodotObject.IsInstanceValid(_layout) || !_layout.IsInsideTree() ||
                    !GodotObject.IsInstanceValid(_options) || !_options.IsInsideTree())
                { Finish(); return; }
                _phase = Phase.Measuring;
                _samples++;
                if (!TryRows(out Rect2 rows)) { RetryOrFail("Rows not measured yet"); return; }

                // All rectangles below use viewport coordinates, including canvas/UI scaling.
                Rect2 area = Bounds(_host.GetGlobalTransformWithCanvas(), _host.Size)
                    .Intersection(_host.GetViewport().GetVisibleRect());
                // Include fixed clipping ancestors above _contentContainer.
                for (Node? node = _host.GetParent(); node is not null; node = node.GetParent())
                    if (node is Control clip && clip.ClipContents)
                        area = area.Intersection(Bounds(clip.GetGlobalTransformWithCanvas(), clip.Size));
                float gap = (_host.GetGlobalTransformWithCanvas().Y * _settings.BottomGap).Length();
                float available = area.Size.Y - gap;
                Rect2 renderedRows = Bounds(_content.GetGlobalTransformWithCanvas(), rows);
                if (available <= 0 || renderedRows.Size.Y > available + _settings.Tolerance)
                { Fail("Options exceed visible area; a scroll layout is required"); return; }

                // Preserve real options offset, VBox separation, minimum height, and child positions.
                float deltaY = area.End.Y - gap - renderedRows.End.Y;
                Transform2D inverseParent = _parent.GetGlobalTransformWithCanvas().AffineInverse();
                Vector2 localDelta = inverseParent * new Vector2(0, deltaY) - inverseParent * Vector2.Zero;
                if (!float.IsFinite(localDelta.X) || !float.IsFinite(localDelta.Y))
                { Fail("Non-finite UI transform"); return; }
                _content.Position += localDelta;

                bool same = _stable > 0 && Near(rows.Position, _lastRows.Position) &&
                    Near(rows.Size, _lastRows.Size) && Near(area.Position, _lastArea.Position) &&
                    Near(area.Size, _lastArea.Size) && MathF.Abs(_options.Size.X - _lastWidth) <= _settings.Tolerance;
                _stable = same ? _stable + 1 : 1;
                _lastRows = rows; _lastArea = area; _lastWidth = _options.Size.X;
                if (_stable >= _settings.StableSamples)
                {
                    // The old tween's delayed focus callback was killed; restore keyboard focus explicitly.
                    for (int i=0; i<_options.GetChildCount(); i++)
                        if (_options.GetChild(i) is Control control) control.FocusMode = Control.FocusModeEnum.All;
                    Finish();
                    if (_layout.IsVisibleInTree()) _layout.DefaultFocusedControl?.GrabFocus();
                    Log.Info($"[NeowRerollMod] measured-reflow complete: contentY={_content.Position.Y}, " +
                        $"rowsBottom={renderedRows.End.Y + deltaY}, areaBottom={area.End.Y}, samples={_samples}");
                    NotifySettled();
                }
                else RetryOrFail("Layout did not stabilize");
            }
            catch (Exception exception) { Fail(exception.ToString()); }
        }

        private bool TryRows(out Rect2 rows)
        {
            rows = default;
            if (_options.Size.Y + _settings.Tolerance < _options.GetCombinedMinimumSize().Y) return false;
            bool any = false;
            float previousBottom = float.NegativeInfinity;
            Transform2D inverseContent = _content.GetGlobalTransformWithCanvas().AffineInverse();
            for (int i=0; i<_options.GetChildCount(); i++)
            {
                Node node = _options.GetChild(i);
                if (node is not Control child || !child.Visible) continue;
                Vector2 size = child.Size, minimum = child.GetCombinedMinimumSize();
                if (size.X <= 0 || size.Y <= 0 || size.Y + _settings.Tolerance < minimum.Y ||
                    size.X + _settings.Tolerance < minimum.X)
                    return false;
                Rect2 box = Bounds(inverseContent * child.GetGlobalTransformWithCanvas(), size);
                // Newly added VBox children can temporarily all sit at y=0 before sorting.
                if (box.Position.Y + _settings.Tolerance < previousBottom) return false;
                previousBottom = box.End.Y;
                rows = any ? rows.Merge(box) : box;
                any = true;
            }
            return any;
        }

        private bool Near(Vector2 a, Vector2 b) =>
            MathF.Abs(a.X-b.X) <= _settings.Tolerance && MathF.Abs(a.Y-b.Y) <= _settings.Tolerance;

        private void RetryOrFail(string reason)
        {
            if (_samples >= _settings.MaxSamples) Fail(reason);
        }

        private void Fail(string reason)
        {
            Log.Error("[NeowRerollMod] measured-reflow failed: " + reason);
            Finish();
            NotifySettled();
        }

        private void NotifySettled()
        {
            try { _onSettled?.Invoke(); }
            catch (Exception exception) { Log.Error("[NeowRerollMod] reflow notification failed: " + exception); }
        }

        private void Finish()
        {
            Stop();
            if (Jobs.TryGetValue(_layout, out var current) && ReferenceEquals(current, this))
                Jobs.Remove(_layout);
        }
    }

    private static Rect2 Bounds(Transform2D transform, Vector2 size) =>
        Bounds(transform, new Rect2(Vector2.Zero, size));

    private static Rect2 Bounds(Transform2D transform, Rect2 rect)
    {
        Vector2 a=transform*rect.Position, b=transform*new Vector2(rect.End.X,rect.Position.Y);
        Vector2 c=transform*rect.End, d=transform*new Vector2(rect.Position.X,rect.End.Y);
        float left=MathF.Min(MathF.Min(a.X,b.X),MathF.Min(c.X,d.X));
        float right=MathF.Max(MathF.Max(a.X,b.X),MathF.Max(c.X,d.X));
        float top=MathF.Min(MathF.Min(a.Y,b.Y),MathF.Min(c.Y,d.Y));
        float bottom=MathF.Max(MathF.Max(a.Y,b.Y),MathF.Max(c.Y,d.Y));
        return new Rect2(left,top,right-left,bottom-top);
    }
}

[HarmonyPatch(typeof(NAncientEventLayout), nameof(NAncientEventLayout._ExitTree))]
internal static class NeowMeasuredReflowExitPatch
{
    private static void Prefix(NAncientEventLayout __instance) => NeowMeasuredReflow.Cancel(__instance);
}
