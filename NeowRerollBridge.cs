using System;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes.Events;

namespace NeowRerollDraft;

// Composite IRerollBridge routing strictly between LocalRerollBridge (confirmed SP)
// and MultiplayerRerollBridge (bound fresh standard MP scope). Never routes MP to SP.
public sealed class NeowRerollBridge : IRerollBridge
{
    private readonly LocalRerollBridge _local;
    private readonly MultiplayerRerollBridge _multiplayer;

    public event Action<Neow>? AvailabilityChanged;

    internal NeowRerollBridge(LocalRerollBridge local, MultiplayerRerollBridge multiplayer)
    {
        _local = local ?? throw new ArgumentNullException(nameof(local));
        _multiplayer = multiplayer ?? throw new ArgumentNullException(nameof(multiplayer));
        _local.AvailabilityChanged += ForwardAvailabilityChanged;
        _multiplayer.AvailabilityChanged += ForwardAvailabilityChanged;
    }

    public void ObserveInitial(Neow model, bool isPreFinished)
    {
        if (model is null) return;
        if (_multiplayer.HasScopeForModel(model))
        {
            _multiplayer.ObserveInitial(model, isPreFinished);
            return;
        }

        if (LocalRerollBridge.IsSingleplayerContext(model))
        {
            _local.ObserveInitial(model, isPreFinished);
        }
    }

    public void ObserveState(Neow model)
    {
        if (model is null) return;
        if (_multiplayer.HasScopeForModel(model))
        {
            _multiplayer.ObserveState(model);
            return;
        }

        if (LocalRerollBridge.IsSingleplayerContext(model))
        {
            _local.ObserveState(model);
        }
    }

    public void ObserveCleanup(Neow model)
    {
        if (model is null) return;
        if (_multiplayer.HasScopeForModel(model))
        {
            _multiplayer.ObserveCleanup(model);
            return;
        }

        if (LocalRerollBridge.IsSingleplayerContext(model))
        {
            _local.ObserveCleanup(model);
        }
    }

    public bool CanRequest(Neow model) => GetRequestBlockReason(model) == RerollBlockReason.None;

    public RerollBlockReason GetRequestBlockReason(Neow? model)
    {
        if (model is null) return RerollBlockReason.NoModel;
        if (_multiplayer.IsControlledModel(model))
            return _multiplayer.GetRequestBlockReason(model);
        if (_multiplayer.HasScopeForModel(model))
            return RerollBlockReason.UnsupportedContext;
        if (LocalRerollBridge.IsSingleplayerContext(model))
            return _local.GetRequestBlockReason(model);
        if (!NeowMultiplayerCompatibility.IsMpPatchesInstalled &&
            model.Owner?.RunState is { Players.Count: > 1 })
            return RerollBlockReason.MultiplayerUnavailable;
        return RerollBlockReason.UnsupportedContext;
    }

    public bool IsAwaitingProtocolResume(Neow model)
    {
        if (model is null) return false;
        return _multiplayer.IsControlledModel(model) && _multiplayer.IsAwaitingProtocolResume(model);
    }

    public bool IsAsyncMultiplayerModel(Neow model)
    {
        return model is not null && _multiplayer.IsControlledModel(model);
    }

    public bool TryRequest(Neow model)
    {
        if (model is null) return false;
        if (_multiplayer.IsControlledModel(model))
            return _multiplayer.TryRequest(model);
        if (_multiplayer.HasScopeForModel(model))
        {
            Log.Info($"[NeowRerollMod] bridge-rejected: {RerollBlockReason.UnsupportedContext}");
            return false;
        }
        if (LocalRerollBridge.IsSingleplayerContext(model))
            return _local.TryRequest(model);

        Log.Info($"[NeowRerollMod] bridge-rejected: {GetRequestBlockReason(model)}");
        return false;
    }

    public bool TryPrepareUiChoice(
        Neow model,
        EventOption option,
        int index,
        NAncientEventLayout layout,
        out LocalChoiceTicket? ticket)
    {
        ticket = null;
        if (model is null) return true;
        if (_multiplayer.IsControlledModel(model))
            return _multiplayer.TryPrepareUiChoice(model, option, index, layout, out ticket);
        if (LocalRerollBridge.IsSingleplayerContext(model))
            return _local.TryPrepareUiChoice(model, option, index, layout, out ticket);
        return true;
    }

    public void FinalizeUiChoice(LocalChoiceTicket? ticket, Exception? nativeException)
    {
        if (ticket is null) return;
        if (ticket.IsMultiplayer)
            _multiplayer.FinalizeUiChoice(ticket, nativeException);
        else
            _local.FinalizeUiChoice(ticket, nativeException);
    }

    public void NotifyFault(Neow model, Exception exception)
    {
        try
        {
            if (model is not null && _multiplayer.IsControlledModel(model))
                _multiplayer.NotifyFault(model, exception);
            else if (model is not null && LocalRerollBridge.IsSingleplayerContext(model))
                _local.NotifyFault(model, exception);
            else
                Log.Error($"[NeowRerollMod] Reroll fault (unscoped): {exception}");
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] NotifyFault failed unexpectedly: {ex}");
        }
    }

    private void ForwardAvailabilityChanged(Neow model)
    {
        try
        {
            AvailabilityChanged?.Invoke(model);
        }
        catch (Exception ex)
        {
            Log.Error($"[NeowRerollMod] AvailabilityChanged forwarding threw: {ex}");
        }
    }
}
