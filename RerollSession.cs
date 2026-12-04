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
    private readonly bool _strictMultiplayer;
    private EventOption[] _baseline;
    private Candidate? _pending;
    private string? _lastCommittedDigest;
    private byte[] _currentPageDigestBytes;

    private sealed record Candidate(ulong Generation, ulong Seed, string Digest,
        byte[] DigestBytes, List<EventOption> Options);

    public RerollPhase Phase { get; private set; } = RerollPhase.Ready;
    public ulong Generation { get; private set; }
    public Neow Model => _model;
    public string? LastCommittedDigest => _lastCommittedDigest;
    public ulong LastCommittedSeed { get; private set; }
    public string CurrentPageDigest { get; private set; }
    public bool IsNativeStateUncertain { get; private set; }

    public RerollSession(Neow model, bool isPreFinished, ulong? maxRerolls, bool strictMultiplayer = false)
    {
        _model = model;
        _maxRerolls = maxRerolls;
        _strictMultiplayer = strictMultiplayer;
        if (isPreFinished) throw new InvalidOperationException("Pre-finished Neow is unsupported.");
        RequireNativeInitialPage();
        _baseline = model.CurrentOptions.ToArray();
        _currentPageDigestBytes = RerollDeterminism.OptionDigestBytes(0UL, 0UL, _baseline);
        CurrentPageDigest = Convert.ToHexString(_currentPageDigestBytes);
    }

    public byte[] GetCurrentPageDigestBytesCopy()
    {
        var copy = new byte[_currentPageDigestBytes.Length];
        Buffer.BlockCopy(_currentPageDigestBytes, 0, copy, 0, _currentPageDigestBytes.Length);
        return copy;
    }

    public bool CanReserve => Phase == RerollPhase.Ready && !_model.IsFinished &&
        Generation < ulong.MaxValue &&
        (!_maxRerolls.HasValue || Generation < _maxRerolls.Value) && MatchesBaseline();

    public bool MatchesCurrentBaseline() => MatchesBaseline();

    public bool MatchesCurrentPage(ReadOnlySpan<byte> expectedDigest) =>
        MatchesBaseline() && RerollDeterminism.DigestsEqual(_currentPageDigestBytes, expectedDigest);

    // On-demand verification at commit/choice boundaries (never per-frame): verifies option references,
    // _generatedOptions cache identity, and live TextKey / Relic.Id.Entry digest against expectedDigest.
    public bool VerifyLivePageIntegrity(ReadOnlySpan<byte> expectedDigest)
    {
        if (!MatchesBaseline() || !HasMatchingGeneratedCache())
            return false;

        try
        {
            byte[] liveDigest = RerollDeterminism.OptionDigestBytes(Generation, LastCommittedSeed, _model.CurrentOptions);
            return RerollDeterminism.DigestsEqual(liveDigest, _currentPageDigestBytes) &&
                   RerollDeterminism.DigestsEqual(liveDigest, expectedDigest);
        }
        catch
        {
            return false;
        }
    }

    public bool VerifyLivePageIntegrity() => VerifyLivePageIntegrity(_currentPageDigestBytes);

    public bool HasExactOptionReference(int index, EventOption option) =>
        index >= 0 && index < _model.CurrentOptions.Count &&
        ReferenceEquals(_model.CurrentOptions[index], option) &&
        index < _baseline.Length && ReferenceEquals(_baseline[index], option);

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

    // Used in singleplayer after a safe pre-publish failure (e.g. UI attach or Prepare failure where
    // both _generatedOptions and Rng were cleanly restored and the baseline page is intact).
    public bool TryBeginChoiceAfterSafeFailure(ulong expectedGeneration)
    {
        if (IsNativeStateUncertain || Phase != RerollPhase.Faulted ||
            expectedGeneration != Generation || !MatchesBaseline() || !HasMatchingGeneratedCache())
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
            List<EventOption>? options = null;
            Exception? bodyException = null;
            // This block must remain synchronous: no await while the native Rng is substituted.
            try
            {
                NeowNative.SetRng(_model, new Rng(seed));
                options = NeowNative.Generate(_model).ToList();
                ValidateOptions(options, _strictMultiplayer);
            }
            catch (Exception ex)
            {
                bodyException = ex;
            }
            finally
            {
                // Keep both the live page and its native run-history cache unchanged until Commit.
                // Attempt both restorations independently so one failure cannot skip restoring the other.
                Exception? restoreGeneratedEx = null;
                Exception? restoreRngEx = null;
                try { NeowNative.Generated.SetValue(_model, previousGenerated); }
                catch (Exception ex) { restoreGeneratedEx = ex; }
                try { NeowNative.SetRng(_model, previousRng); }
                catch (Exception ex) { restoreRngEx = ex; }

                if (restoreGeneratedEx is not null || restoreRngEx is not null)
                {
                    IsNativeStateUncertain = true;
                    Phase = RerollPhase.Faulted;
                    if (bodyException is null && restoreGeneratedEx is not null && restoreRngEx is null)
                        throw restoreGeneratedEx;
                    if (bodyException is null && restoreRngEx is not null && restoreGeneratedEx is null)
                        throw restoreRngEx;

                    var errors = new List<Exception>(3);
                    if (bodyException is not null) errors.Add(bodyException);
                    if (restoreGeneratedEx is not null) errors.Add(restoreGeneratedEx);
                    if (restoreRngEx is not null) errors.Add(restoreRngEx);
                    throw new AggregateException("Prepare failed during candidate generation or member restoration.", errors);
                }
            }

            if (bodyException is not null)
            {
                if (!MatchesBaseline() || !HasMatchingGeneratedCache())
                    IsNativeStateUncertain = true;
                throw bodyException;
            }

            if (!MatchesBaseline())
            {
                IsNativeStateUncertain = true;
                throw Error("Native generation changed the active page.");
            }
            byte[] digestBytes = RerollDeterminism.OptionDigestBytes(nextGeneration, seed, options!);
            string digest = Convert.ToHexString(digestBytes);
            _pending = new Candidate(nextGeneration, seed, digest, digestBytes, options!);
            Phase = RerollPhase.Prepared;
            return digest;
        }
        catch
        {
            if (!MatchesBaseline() || !HasMatchingGeneratedCache())
                IsNativeStateUncertain = true;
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
            LastCommittedSeed = candidate.Seed;
            _lastCommittedDigest = candidate.Digest;
            _currentPageDigestBytes = candidate.DigestBytes;
            CurrentPageDigest = candidate.Digest;
            _baseline = candidate.Options.ToArray();
            _pending = null;
            if (_model.IsFinished || !MatchesBaseline() || !HasMatchingGeneratedCache())
                throw Error("Unexpected state after native publication.");
            Phase = RerollPhase.Ready;
        }
        catch
        {
            // StateChanged may throw AFTER SetEventState has changed the model. Do not pretend to roll back.
            IsNativeStateUncertain = true;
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

    // Main-thread hard fault entry used by multiplayer coordinator on protocol or transport failure.
    public void ForceFault()
    {
        _pending = null;
        Phase = RerollPhase.Faulted;
    }

    // A committed model is not interactable until the bridge has received the global Resume.
    // The bridge must enforce that additional gate; Phase.Ready alone is insufficient online.
    public void ObserveNativeState()
    {
        if (Phase == RerollPhase.Publishing) return;
        if (Phase == RerollPhase.Faulted) return;
        if (_model.IsFinished) { Finish(); return; }
        if (Phase != RerollPhase.ChoiceSubmitted && !MatchesBaseline())
        {
            IsNativeStateUncertain = true;
            Phase = RerollPhase.Faulted;
        }
    }

    public void Finish()
    {
        _pending = null;
        if (Phase != RerollPhase.Faulted)
            Phase = RerollPhase.Finished;
    }

    private void RequireNativeInitialPage()
    {
        if (!_model.IsMutable || _model.Owner is null || _model.IsFinished ||
            _model.Owner.RunState.Modifiers.Count != 0 || _model.DebugOption is not null ||
            (_strictMultiplayer && _model.IsShared) ||
            !Hook.ShouldAllowAncient(_model.Owner.RunState, _model.Owner, _model))
            throw Error("Not an eligible standard initial Neow page.");

        ValidateOptions(_model.CurrentOptions, _strictMultiplayer);
        if (!HasMatchingGeneratedCache())
            throw Error("Missing/mismatched native GeneratedOptions cache.");
    }

    private bool HasMatchingGeneratedCache()
    {
        if (NeowNative.Generated.GetValue(_model) is not List<EventOption> generated ||
            generated.Count != _model.CurrentOptions.Count)
            return false;
        for (int i = 0; i < generated.Count; i++)
            if (!ReferenceEquals(generated[i], _model.CurrentOptions[i]))
                return false;
        return true;
    }

    private static void ValidateOptions(IReadOnlyList<EventOption> options, bool strictMultiplayer)
    {
        if (strictMultiplayer)
        {
            if (options.Count != 3)
                throw new InvalidOperationException($"Multiplayer Neow requires exactly 3 options (found {options.Count}).");
            for (int i = 0; i < options.Count; i++)
            {
                EventOption opt = options[i];
                if (opt is null || opt.Relic is null || opt.WasChosen || opt.IsLocked || opt.IsProceed ||
                    string.IsNullOrEmpty(opt.TextKey) || string.IsNullOrEmpty(opt.Relic.Id.Entry))
                    throw new InvalidOperationException($"Invalid/locked/proceed/selected MP Neow option at slot {i}.");
            }
            return;
        }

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
