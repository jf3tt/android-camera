using AndroidCamera.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AndroidCamera.ViewModels;

/// <summary>
/// Edits a part of the settings and applies it after a short pause while the user keeps editing. Each editor owns some of the
/// fields (<see cref="Merge"/>) and writes only those, merged into the settings as they are when applied, so two editors that
/// change different settings at the same time do not undo each other. A pushed state (after an apply, or a change made in the
/// tray or another editor) is shown unless an edit is waiting to be applied.
/// </summary>
public abstract partial class PreferencesEditor : ObservableObject, IDisposable
{
    protected readonly CameraSession Session;
    private readonly TimeSpan _delay;
    private CancellationTokenSource? _pending;
    private bool _syncing;
    private bool _dirty;
    private bool _disposed;

    protected PreferencesEditor(CameraSession session, TimeSpan delay)
    {
        Session = session;
        _delay = delay;
        Model = session.Current;
        session.Updated += OnUpdated;
    }

    /// <summary>The settings as edited here; only the fields this editor owns differ from what is applied.</summary>
    protected Preferences Model { get; private set; }

    /// <summary>Takes this editor's fields from <paramref name="edited"/> into <paramref name="current"/>.</summary>
    protected abstract Preferences Merge(Preferences current, Preferences edited);

    /// <summary>
    /// Why the edited settings cannot be applied yet, shown as <see cref="Error"/>; null when they can. An empty string keeps
    /// them unapplied without a message (a field explains itself).
    /// </summary>
    protected virtual string? Invalid(Preferences merged) => merged.IsValid() ? null : Messages.InvalidPrefs;

    /// <summary>Called after the settings were applied (<paramref name="old"/> is what was applied before).</summary>
    protected virtual void OnApplied(Preferences old, Preferences next) { }

    /// <summary>Called with every monitor state, after the edited settings were brought up to date.</summary>
    protected virtual void OnState(MonitorState state) { }

    /// <summary>Called after <see cref="Model"/> was replaced from outside, before every property is announced as changed.</summary>
    protected virtual void OnLoaded() { }

    // ---- Status ----

    [ObservableProperty] private string _error = "";
    public bool HasError => Error.Length > 0;
    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    // ---- Applying ----

    protected void Change(string name, Func<Preferences, Preferences> update, params string[] alsoChanged)
    {
        if (_syncing) return;
        var next = update(Model);
        if (next == Model) return;
        Model = next;
        OnPropertyChanged(name);
        foreach (var n in alsoChanged) OnPropertyChanged(n);
        _dirty = true;
        _pending?.Cancel();
        _pending?.Dispose();
        var cts = _pending = new CancellationTokenSource();
        _ = ApplyAfterDelayAsync(cts.Token);
    }

    private async Task ApplyAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(_delay, ct);
            await ApplyNowAsync();
        }
        catch (OperationCanceledException) { /* superseded by a newer edit */ }
    }

    /// <summary>Applies the current values now. Invalid values (an unfinished address) are not applied.</summary>
    public async Task ApplyNowAsync()
    {
        var edited = Model;
        _dirty = false;
        if (Invalid(Merge(Session.Current, edited)) is { } why)
        {
            _dirty = true; // nothing was applied; do not let a pushed state overwrite the edit
            Error = why;
            return;
        }
        try
        {
            var old = Session.Current;
            // Merged into the settings as they are when applied, so a change made meanwhile by another editor is kept.
            await Session.UpdateAsync(current => Merge(current, edited));
            Error = "";
            OnApplied(old, Session.Current);
        }
        catch (Exception e) when (e is CameraException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Error = e.Message;
        }
    }

    /// <summary>Replaces this editor's fields with <paramref name="values"/> and applies them now.</summary>
    protected async Task ResetToAsync(Preferences values)
    {
        _pending?.Cancel();
        LoadFrom(Merge(Model, values));
        await ApplyNowAsync();
    }

    private void OnUpdated(MonitorState s)
    {
        if (_disposed) return;
        if (s.Settings is { } settings)
        {
            if (!_dirty)
            {
                if (settings != Model) LoadFrom(settings);
            }
            else
            {
                // Keep the fields of other editors current without touching an edit that is not applied yet.
                var merged = Merge(settings, Model);
                if (merged != Model) Model = merged;
            }
        }
        OnState(s);
    }

    protected void LoadFrom(Preferences p)
    {
        _syncing = true;
        try
        {
            Model = p;
            OnLoaded();
            OnPropertyChanged(string.Empty); // every property
        }
        finally
        {
            _syncing = false;
        }
    }

    public virtual void Dispose()
    {
        _disposed = true;
        Session.Updated -= OnUpdated;
        _pending?.Cancel();
        _pending?.Dispose();
        GC.SuppressFinalize(this);
    }
}
