using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows.Threading;
using P1.C1.Core;
using P1.C1.ModelEntities.UndoInterfaces;

internal static class NativeGrain
{
    internal enum ReceiptState { None, MatchesApplied, MatchesOriginal, Changed, OutsideEdit, DifferentTarget }
    private static readonly ConditionalWeakTable<ICoreVariant, ObservedOwnership> Observations = new();

    internal readonly record struct GrainSettings(Guid VariantId, int Type, double Impact, double Granularity)
    {
        internal GrainValues Values => new(Type, Impact, Granularity);
    }

    internal readonly record struct GrainStatus(GrainSettings Current, ReceiptState Receipt);

    internal static GrainSettings Read(object window)
    {
        return ReadValues(HostProfile.ReadSelection(window).Variant);
    }

    internal static void Apply(
        object window,
        VariantLookStore looks,
        Guid expectedVariantId,
        int type,
        double impact,
        double granularity)
    {
        if (type is < 0 or > 5)
            throw new ArgumentOutOfRangeException(nameof(type));
        CheckSlider(impact, nameof(impact));
        CheckSlider(granularity, nameof(granularity));

        var target = SelectedTarget(window, expectedVariantId);
        var current = ReadValues(target.Variant);
        var next = new GrainSettings(
            expectedVariantId,
            type,
            (float)impact,
            // Capture One's Granularity slider is disabled for Fine Grain.
            type == 0 ? current.Granularity : (float)granularity);
        if (current == next)
            return;

        // Persist the baseline and expected host values before touching any native setter.
        var observation = Observe(target, looks.GrainReceipts);
        var receipt = looks.GrainReceipts.Prepare(expectedVariantId, ReadTarget(target), current.Values, next.Values,
            retainOriginal: !observation.RevokedInProcess);
        observation.BeginOwnership(receipt);
        CommitChange(window, target, looks.GrainReceipts, receipt, observation, current, next, "Spektrafilm: Capture One Grain");
    }

    internal static bool HasApplied(object window, VariantLookStore looks, Guid expectedVariantId)
        => ReadStatus(window, looks, expectedVariantId).Receipt == ReceiptState.MatchesApplied;

    internal static GrainStatus ReadStatus(object window, VariantLookStore looks, Guid expectedVariantId)
    {
        var target = SelectedTarget(window, expectedVariantId);
        var current = ReadValues(target.Variant);
        var receipt = looks.GrainReceipts.Read(expectedVariantId);
        if (receipt is null)
            return new GrainStatus(current, ReceiptState.None);
        if (!receipt.IsFor(ReadTarget(target)))
            return new GrainStatus(current, ReceiptState.DifferentTarget);
        if (receipt.OwnershipRevoked)
            return new GrainStatus(current, ReceiptState.OutsideEdit);
        var observation = Observe(target, looks.GrainReceipts);
        observation.RememberReceipt(receipt);
        return new GrainStatus(current, receipt switch
        {
            _ when observation.RevokedInProcess => ReceiptState.OutsideEdit,
            _ when receipt.Matches(current.Values) => ReceiptState.MatchesApplied,
            _ when receipt.Original == current.Values => ReceiptState.MatchesOriginal,
            _ => ReceiptState.Changed,
        });
    }

    internal static void Restore(object window, VariantLookStore looks, Guid expectedVariantId)
    {
        var target = SelectedTarget(window, expectedVariantId);
        var current = ReadValues(target.Variant);
        var receipt = looks.GrainReceipts.Read(expectedVariantId);
        if (receipt is null)
            throw new InvalidOperationException("There is no Spektrafilm grain adjustment to restore.");
        if (!receipt.IsFor(ReadTarget(target)))
            throw new InvalidOperationException("The saved grain record belongs to a different Capture One catalog or source image.");
        var observation = Observe(target, looks.GrainReceipts);
        observation.RememberReceipt(receipt);
        if (receipt.OwnershipRevoked || observation.RevokedInProcess)
            throw new InvalidOperationException("Capture One Grain changed outside Spektrafilm. Apply different grain settings to set a new baseline.");
        if (current.Values == receipt.Original)
            throw new InvalidOperationException("Capture One Grain is already at the saved original values.");
        if (!receipt.Matches(current.Values))
            throw new InvalidOperationException("Capture One Grain changed since the panel applied it.");

        var original = new GrainSettings(expectedVariantId, receipt.Original.Type, receipt.Original.Impact, receipt.Original.Granularity);
        // Keep the receipt if native persistence lags behind the successful restore.
        // A restored value invalidates ownership on both this and future launches.
        CommitChange(window, target, looks.GrainReceipts, receipt, observation, current, original, "Spektrafilm: Restore Capture One Grain");
    }

    private static void CommitChange(object window, HostProfile.Selection target, GrainReceiptStore store,
        GrainReceipt receipt, ObservedOwnership observation, GrainSettings before, GrainSettings after, string operation)
    {
        var undo = (target.Document as IUndo)?.UndoManager;
        if (undo is not IGroupingUndoManager scopes)
            throw new InvalidOperationException("Capture One Undo is unavailable for this catalog.");
        var variant = target.Variant;
        void VerifySelection()
        {
            var selected = SelectedTarget(window, after.VariantId);
            if (!ReferenceEquals(selected.Document, target.Document) || !receipt.IsFor(ReadTarget(selected)))
                throw new InvalidOperationException("The selected catalog changed. Choose the grain settings again.");
        }
        observation.RunOwned(() => ChangeWithReceipt(variant, store, receipt, observation, after,
            () => SetValues(variant, scopes, after, before, operation, VerifySelection)));
        // Only a verified transaction contributes an item to the native Undo history.
        try { undo.Do(new GrainHistoryAction(variant, scopes, observation, before, after, operation)); }
        catch (Exception error)
        {
            throw new InvalidOperationException("Capture One accepted the grain settings but could not add an Undo entry. Use the Spektrafilm grain controls to check its current values.", error);
        }
    }

    private static void ChangeWithReceipt(ICoreVariant target, GrainReceiptStore store,
        GrainReceipt receipt, ObservedOwnership observation, GrainSettings requested, Action change)
    {
        Exception? failure = null;
        try { change(); }
        catch (Exception error) { failure = error; }
        try
        {
            var actual = ReadValues(target);
            if (actual != requested)
            {
                if (failure is null)
                    failure = new InvalidOperationException("Capture One did not accept all grain settings.");
                if (actual.Values != receipt.Original && !receipt.Matches(actual.Values))
                {
                    var partial = receipt with { Applied = actual.Values, PreviousApplied = receipt.Applied };
                    store.Save(partial);
                    observation.RememberReceipt(partial);
                }
            }
        }
        catch (Exception verificationError)
        {
            failure = failure is null ? verificationError : new AggregateException(
                "Capture One Grain could not be changed safely and its resulting values could not be verified.", failure, verificationError);
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static HostProfile.Selection SelectedTarget(object window, Guid expectedVariantId)
    {
        var target = HostProfile.ReadSelection(window);
        if (target.Variant.UUID != expectedVariantId)
            throw new InvalidOperationException("The selected image changed. Choose the grain settings again.");
        return target;
    }

    private static GrainSettings ReadValues(ICoreVariant variant) =>
        new(variant.UUID, (int)variant.FilmGrainType, variant.FilmGrainAmount, variant.FilmGrainGranularity);

    private static GrainTarget ReadTarget(HostProfile.Selection selection) =>
        new(selection.Document.UUID, selection.Variant.CoreImage?.UUID ?? Guid.Empty);

    internal static void WatchExisting(HostProfile.Selection selection, GrainReceiptStore store)
    {
        if (Observations.TryGetValue(selection.Variant, out _))
            return;
        try
        {
            if (store.Read(selection.Variant.UUID) is { Version: 2 } receipt && receipt.IsFor(ReadTarget(selection)))
                Observe(selection, store).RememberReceipt(receipt);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            StartupHook.Log("Spektrafilm Grain ownership: " + error.GetBaseException().Message);
        }
    }

    private static ObservedOwnership Observe(HostProfile.Selection selection, GrainReceiptStore store) =>
        Observations.GetValue(selection.Variant, variant => new(variant, ReadTarget(selection), store));

    // The native object owns the event. The weak table follows its lifetime,
    // including when the user moves between variants and catalog windows.
    private sealed class ObservedOwnership
    {
        private readonly Guid variant;
        private readonly GrainTarget target;
        private readonly GrainReceiptStore store;
        private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        private GrainReceipt? activeReceipt;
        private DispatcherTimer? retryTimer;
        private int retriesLeft;
        private int ownedChanges;

        internal ObservedOwnership(ICoreVariant source, GrainTarget target, GrainReceiptStore store)
        {
            variant = source.UUID;
            this.target = target;
            this.store = store;
            source.PropertyChangedOldNewVal += Changed;
        }

        internal bool RevokedInProcess { get; private set; }

        internal void RememberReceipt(GrainReceipt receipt)
        {
            if (!RevokedInProcess)
                activeReceipt = receipt.Version == 2 ? receipt : null;
        }

        internal void BeginOwnership(GrainReceipt receipt)
        {
            StopRetry();
            RevokedInProcess = false;
            RememberReceipt(receipt);
        }

        internal void RunOwned(Action change)
        {
            ownedChanges++;
            try { change(); }
            finally { ownedChanges--; }
        }

        private void Changed(object sender, string name, object? oldValue, object? newValue)
        {
            if (ownedChanges != 0 || RevokedInProcess || Equals(oldValue, newValue)
                || name is not (nameof(ICoreVariant.FilmGrainType) or nameof(ICoreVariant.FilmGrainAmount) or nameof(ICoreVariant.FilmGrainGranularity)))
                return;
            RevokedInProcess = true;
            if (activeReceipt is not null && !PersistRevocation(logFailure: true))
            {
                retriesLeft = 20;
                retryTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background,
                    RetryRevocation, dispatcher);
            }
        }

        private void RetryRevocation(object? sender, EventArgs args)
        {
            retriesLeft--;
            if (PersistRevocation(logFailure: retriesLeft == 0) || retriesLeft == 0)
                StopRetry();
        }

        private void StopRetry()
        {
            retryTimer?.Stop();
            retryTimer = null;
        }

        private bool PersistRevocation(bool logFailure)
        {
            try
            {
                // An older retry must never revoke a replacement receipt.
                if (store.Read(variant) is { Version: 2 } receipt && receipt == activeReceipt && receipt.IsFor(target))
                    store.Save(receipt with { Version = 3 });
                activeReceipt = null;
                return true;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                if (logFailure)
                    StartupHook.Log("Could not persist the Capture One Grain restore restriction: " + error.GetBaseException().Message);
                return false;
            }
        }
    }

    private static void SetValues(
        ICoreVariant variant,
        IGroupingUndoManager manager,
        GrainSettings values,
        GrainSettings current,
        string operation,
        Action? verifySelection = null)
    {
        var grainType = typeof(ICoreVariant).GetProperty(nameof(ICoreVariant.FilmGrainType))
            ?? throw new MissingMemberException(typeof(ICoreVariant).FullName, nameof(ICoreVariant.FilmGrainType));
        if (!grainType.CanWrite || !grainType.PropertyType.IsEnum)
            throw new InvalidOperationException("This Capture One version exposes an incompatible grain type.");
        var steps = new List<NativeAdjustmentTransaction.Step>();
        if (values.Type != current.Type)
            steps.Add(new("grain type",
                () => grainType.SetValue(variant, Enum.ToObject(grainType.PropertyType, values.Type)),
                () => grainType.SetValue(variant, Enum.ToObject(grainType.PropertyType, current.Type))));
        if (values.Granularity != current.Granularity)
            steps.Add(new("granularity",
                () => variant.FilmGrainGranularity = (float)values.Granularity,
                () => variant.FilmGrainGranularity = (float)current.Granularity));
        if (values.Impact != current.Impact)
            steps.Add(new("amount",
                () => variant.FilmGrainAmount = (float)values.Impact,
                () => variant.FilmGrainAmount = (float)current.Impact));
        verifySelection?.Invoke();
        var scope = manager.NoUndoScope(operation);
        NativeAdjustmentTransaction.Execute(steps, scope.EndScope, restore =>
        {
            var rollback = manager.NoUndoScope(operation + " rollback");
            try { restore(); }
            finally { rollback.EndScope(); }
        }, verifySelection, () =>
        {
            if (ReadValues(variant) != values)
                throw new InvalidOperationException("Capture One did not accept all grain settings.");
        });
    }

    private sealed class GrainHistoryAction(ICoreVariant variant, IGroupingUndoManager manager, ObservedOwnership observation,
        GrainSettings before, GrainSettings after, string operation) : IUndoableAction
    {
        private bool registered;
        public bool CanUndo => true;
        public string Name => operation;

        public void Do()
        {
            if (!registered)
            {
                registered = true;
                return;
            }
            Replay(before, after);
        }

        public void Undo() => Replay(after, before);

        private void Replay(GrainSettings expected, GrainSettings desired)
        {
            try
            {
                if (ReadValues(variant) != expected)
                    throw new InvalidOperationException("Capture One Grain no longer matches the recorded values.");
                observation.RunOwned(() => SetValues(variant, manager, desired, expected, operation));
            }
            catch (Exception error) { StartupHook.Log("Spektrafilm Grain Undo: " + error.GetBaseException().Message); }
        }
    }

    private static void CheckSlider(double value, string name)
    {
        if (!double.IsFinite(value) || value is < 0 or > 100)
            throw new ArgumentOutOfRangeException(name, "Capture One Grain uses a 0–100 scale.");
    }

}
