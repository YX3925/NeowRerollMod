using System;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Runs;

namespace NeowRerollDraft;

public sealed class LocalRerollBridge : IRerollBridge
{
    private readonly string _seedDomain;
    private readonly int _algorithmVersion;
    private readonly ulong? _maxRerolls;
    private readonly ConditionalWeakTable<Neow, RerollSession> _sessions = new();
    private readonly ConditionalWeakTable<Neow, object> _faulted = new();

    public event Action<Neow>? AvailabilityChanged;

    public LocalRerollBridge(string seedDomain = "NeowRerollDraft/standard-options", int algorithmVersion = 1, ulong? maxRerolls = null)
    {
        if (string.IsNullOrWhiteSpace(seedDomain))
            throw new ArgumentException("Seed domain cannot be empty.", nameof(seedDomain));
        if (algorithmVersion <= 0)
            throw new ArgumentOutOfRangeException(nameof(algorithmVersion), "Algorithm version must be positive.");

        _seedDomain = seedDomain;
        _algorithmVersion = algorithmVersion;
        _maxRerolls = maxRerolls;
    }

    public void ObserveInitial(Neow model, bool isPreFinished)
    {
        if (model is null || isPreFinished) return;
        // Do not replace an existing session on duplicate observations
        if (_sessions.TryGetValue(model, out _)) return;

        try
        {
            var session = new RerollSession(model, isPreFinished, _maxRerolls);
            _sessions.Add(model, session);
            Log.Info($"[NeowRerollMod] session-ready: owner={model.Owner?.NetId}, options={model.CurrentOptions.Count}");
            AvailabilityChanged?.Invoke(model);
        }
        catch (Exception ex)
        {
            NotifyFault(model, ex);
        }
    }

    public void ObserveState(Neow model)
    {
        if (model is null) return;
        if (_sessions.TryGetValue(model, out var session))
        {
            try
            {
                session.ObserveNativeState();
                AvailabilityChanged?.Invoke(model);
            }
            catch (Exception ex)
            {
                NotifyFault(model, ex);
            }
        }
    }

    public void ObserveCleanup(Neow model)
    {
        if (model is null) return;
        if (_sessions.TryGetValue(model, out var session))
        {
            try
            {
                session.Finish();
                AvailabilityChanged?.Invoke(model);
            }
            catch (Exception ex)
            {
                NotifyFault(model, ex);
            }
        }
    }

    public bool CanRequest(Neow model) => GetRequestBlockReason(model) == RerollBlockReason.None;

    public RerollBlockReason GetRequestBlockReason(Neow? model)
    {
        if (model is null) return RerollBlockReason.NoModel;
        if (model.IsFinished) return RerollBlockReason.Finished;
        if (model.Owner is null) return RerollBlockReason.OwnerMissing;
        if (!LocalContext.IsMe(model.Owner)) return RerollBlockReason.NotLocalOwner;
        if (_faulted.TryGetValue(model, out _)) return RerollBlockReason.FeatureFaulted;
        if (!IsSingleplayerContext(model)) return RerollBlockReason.UnsupportedContext;
        if (!_sessions.TryGetValue(model, out var session)) return RerollBlockReason.SessionMissing;
        if (session.Phase == RerollPhase.ChoiceSubmitted) return RerollBlockReason.ChoiceAlreadySubmitted;
        if (session.Phase == RerollPhase.Finished) return RerollBlockReason.Finished;
        if (session.Phase == RerollPhase.Faulted) return RerollBlockReason.FeatureFaulted;
        if (session.Phase != RerollPhase.Ready) return RerollBlockReason.Busy;
        if (_maxRerolls.HasValue && session.Generation >= _maxRerolls.Value)
            return RerollBlockReason.LimitReached;
        return session.CanReserve ? RerollBlockReason.None : RerollBlockReason.InitialPageChanged;
    }

    public bool TryRequest(Neow model)
    {
        var block = GetRequestBlockReason(model);
        if (block != RerollBlockReason.None)
        {
            Log.Info($"[NeowRerollMod] bridge-rejected: {block}");
            return false;
        }
        if (!_sessions.TryGetValue(model, out var session) || !session.CanReserve) return false;

        try
        {
            ulong currentGeneration = session.Generation;
            ulong nextGeneration = checked(currentGeneration + 1UL);

            // 1. Atomically claim local slot
            session.Reserve(currentGeneration);

            // 2. Deterministic seed derivation
            string eventVisitKey = GetEventVisitKey(model);
            ulong seed = RerollDeterminism.DeriveSeed(model, eventVisitKey, nextGeneration, _seedDomain, _algorithmVersion);

            // 3. Pre-generate candidate options and obtain digest
            string digest = session.Prepare(nextGeneration, seed);

            // 4. Commit options
            session.Commit(nextGeneration, digest);
            Log.Info($"[NeowRerollMod] reroll-committed: generation={nextGeneration}, digest={digest}");

            AvailabilityChanged?.Invoke(model);
            return true;
        }
        catch (Exception ex)
        {
            NotifyFault(model, ex);
            return false;
        }
    }

    public bool TryBeginChoice(Neow model, ulong? expectedGeneration = null)
    {
        if (model is null) return false;
        if (_sessions.TryGetValue(model, out var session))
        {
            ulong gen = expectedGeneration ?? session.Generation;
            return session.TryBeginChoice(gen);
        }
        return true;
    }

    public void NotifyFault(Neow model, Exception exception)
    {
        if (model is not null)
        {
            _faulted.AddOrUpdate(model, new object());
        }
        Log.Error($"[NeowRerollMod] Reroll fault on Neow (Owner: {model?.Owner?.NetId}): {exception}");
        try
        {
            if (model is not null)
            {
                AvailabilityChanged?.Invoke(model);
            }
        }
        catch
        {
            // Fault notifications must never throw
        }
    }

    internal static bool IsSingleplayerContext(Neow model)
    {
        if (RunManager.Instance is not { IsInProgress: true } runManager) return false;
        if (!runManager.IsSingleplayerOrFakeMultiplayer) return false;
        if (model.Owner?.RunState is not { Players.Count: 1 }) return false;
        return true;
    }

    private static string GetEventVisitKey(Neow model)
    {
        int actIndex = model.Owner?.RunState?.CurrentActIndex ?? 0;
        int floor = model.Owner?.RunState?.TotalFloor ?? 0;
        string entry = model.Id.Entry ?? "NEOW";
        return $"act_{actIndex}_floor_{floor}_{entry}";
    }
}
