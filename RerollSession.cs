using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Random;

namespace NeowRerollDraft;

public enum RerollPhase
{
    Ready,
    Reserved,
    Preparing,
    Prepared,
    Publishing,
    ChoiceSubmitted,
    Finished,
    Faulted
}

// Called only on the game's ordered simulation/main-thread context.
// Reserve and TryBeginChoice MUST be integrated with the real native choice arbiter.
// They are Mod methods, not discovered game APIs.
public sealed class RerollSession
{
    private readonly Neow _model;
    private readonly ulong? _maxRerolls;
    private EventOption[] _baseline;
    private Candidate? _pending;
    private string? _lastCommittedDigest;

    private sealed record Candidate(ulong Generation, ulong Seed, string Digest,
        List<EventOption> Options);

    public RerollPhase Phase { get; private set; } = RerollPhase.Ready;
    public ulong Generation { get; private set; }
    public Neow Model => _model;

    public RerollSession(Neow model, bool isPreFinished, ulong? maxRerolls)
    {
        _model = model;
        _maxRerolls = maxRerolls;
        if (isPreFinished) throw new InvalidOperationException("Pre-finished Neow is unsupported.");
        RequireNativeInitialPage();
        _baseline = model.CurrentOptions.ToArray();
    }

    public bool CanReserve => Phase == RerollPhase.Ready && !_model.IsFinished &&
        (!_maxRerolls.HasValue || Generation < _maxRerolls.Value) && MatchesBaseline();

    public void Reserve(ulong expectedGeneration)
    {
        if (expectedGeneration != Generation || !CanReserve)
            throw Error("Reroll reservation rejected.");
        RequireNativeInitialPage();
        Phase = RerollPhase.Reserved;
    }

    public bool TryBeginChoice(ulong expectedGeneration)
    {
        if (Phase != RerollPhase.Ready || expectedGeneration != Generation || !MatchesBaseline())
            return false;
        Phase = RerollPhase.ChoiceSubmitted;
        return true;
    }

    // Returns the digest to compare across peers before Commit. Does not publish UI state.
    public string Prepare(ulong nextGeneration, ulong seed)
    {
        if (Phase != RerollPhase.Reserved || nextGeneration != checked(Generation + 1UL))
            throw Error("Invalid prepare generation/phase.");
        RequireNativeInitialPage();
        if (!MatchesBaseline()) throw Error("Options changed before prepare.");

        var previousGenerated = NeowNative.Generated.GetValue(_model);
        Rng previousRng = _model.Rng;
        Phase = RerollPhase.Preparing;
        try
        {
            List<EventOption> options;
            // This block must remain synchronous: no await while the native Rng is substituted.
            try
            {
                NeowNative.SetRng(_model, new Rng(seed));
                options = NeowNative.Generate(_model).ToList();
                ValidateOptions(options);
            }
            finally
            {
                // Keep both the live page and its native run-history cache unchanged until Commit.
                NeowNative.Generated.SetValue(_model, previousGenerated);
                NeowNative.SetRng(_model, previousRng);
            }

            if (!MatchesBaseline()) throw Error("Native generation changed the active page.");
            string digest = RerollDeterminism.OptionDigest(nextGeneration, seed, options);
            _pending = new Candidate(nextGeneration, seed, digest, options);
            Phase = RerollPhase.Prepared;
            return digest;
        }
        catch
        {
            Phase = RerollPhase.Faulted;
            throw;
        }
    }

    public void Commit(ulong generation, string agreedDigest)
    {
        if (string.IsNullOrWhiteSpace(agreedDigest)) throw Error("Missing commit digest.");
        // Idempotent duplicate delivery; never republish or obtain relics twice.
        if (generation == Generation && _lastCommittedDigest == agreedDigest) return;
        Candidate candidate = _pending
            ?? throw Error("Commit without a prepared candidate.");
        if (Phase != RerollPhase.Prepared || generation != candidate.Generation ||
            agreedDigest != candidate.Digest || _model.IsFinished || !MatchesBaseline())
            throw Error("Commit rejected.");

        RequireNativeInitialPage();
        Phase = RerollPhase.Publishing;
        try
        {
            // _generatedOptions is read by AncientEventModel.UpdateRunHistory().
            // Both caches must contain the SAME EventOption objects, not newly regenerated options.
            NeowNative.Generated.SetValue(_model, candidate.Options);
            NeowNative.Publish(_model, _model.InitialDescription, candidate.Options);
            Generation = candidate.Generation;
            _lastCommittedDigest = candidate.Digest;
            _baseline = candidate.Options.ToArray();
            _pending = null;
            if (_model.IsFinished || !MatchesBaseline())
                throw Error("Unexpected state after native publication.");
            Phase = RerollPhase.Ready;
        }
        catch
        {
            // StateChanged may throw AFTER SetEventState has changed the model. Do not pretend to roll back.
            Phase = RerollPhase.Faulted;
            throw;
        }
    }

    public void AbortBeforeCommit()
    {
        if (Phase is not (RerollPhase.Reserved or RerollPhase.Prepared) || !MatchesBaseline())
            throw Error("Abort cannot restore this phase.");
        _pending = null;
        Phase = RerollPhase.Ready;
    }

    // A committed model is not interactable until the bridge has received the global Resume.
    // The bridge must enforce that additional gate; Phase.Ready alone is insufficient online.
    public void ObserveNativeState()
    {
        if (Phase == RerollPhase.Publishing) return;
        if (_model.IsFinished) { Finish(); return; }
        if (Phase != RerollPhase.ChoiceSubmitted && !MatchesBaseline())
            Phase = RerollPhase.Faulted;
    }

    public void Finish()
    {
        _pending = null;
        Phase = RerollPhase.Finished;
    }

    private void RequireNativeInitialPage()
    {
        if (!_model.IsMutable || _model.Owner is null || _model.IsFinished ||
            _model.Owner.RunState.Modifiers.Count != 0 || _model.DebugOption is not null ||
            !Hook.ShouldAllowAncient(_model.Owner.RunState, _model.Owner, _model))
            throw Error("Not an eligible standard initial Neow page.");

        ValidateOptions(_model.CurrentOptions);
        if (NeowNative.Generated.GetValue(_model) is not List<EventOption> generated ||
            generated.Count != _model.CurrentOptions.Count)
            throw Error("Missing/mismatched native GeneratedOptions cache.");
        for (int i = 0; i < generated.Count; i++)
            if (!ReferenceEquals(generated[i], _model.CurrentOptions[i]))
                throw Error("Initial page and history cache do not share option instances.");
    }

    private static void ValidateOptions(IReadOnlyList<EventOption> options)
    {
        if (options.Count == 0) throw new InvalidOperationException("Empty Neow candidate.");
        for (int i = 0; i < options.Count; i++)
            if (options[i] is null || options[i].Relic is null || options[i].WasChosen)
                throw new InvalidOperationException($"Invalid/selected Neow option at slot {i}.");
    }

    private bool MatchesBaseline()
    {
        IReadOnlyList<EventOption> current = _model.CurrentOptions;
        if (current.Count != _baseline.Length) return false;
        for (int i = 0; i < current.Count; i++)
            if (!ReferenceEquals(current[i], _baseline[i]) || current[i].WasChosen) return false;
        return true;
    }

    private InvalidOperationException Error(string message) => new(
        $"Neow={_model.Id.Entry}, owner={_model.Owner?.NetId}, generation={Generation}, phase={Phase}: {message}");
}
