using Soenneker.Atomics.ValueBools;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.JSInterop;
using Soenneker.Blazor.Utils.ModuleImport.Abstract;
using Soenneker.Blazor.WebLocks.Abstract;

namespace Soenneker.Blazor.WebLocks;


public sealed class WebLocksInterop(IModuleImportUtil modules) : IWebLocksInterop
{
    private const string ModulePath = "./_content/Soenneker.Blazor.WebLocks/js/weblocksinterop.js";
    private static readonly object _true = true;
    private static readonly object _false = false;

    private readonly ConcurrentDictionary<string, WebLockLease> _leases = new(concurrencyLevel: 4, capacity: 11);
    private readonly CancellationTokenSource _lifetime = new();
    private ValueAtomicBool _disposed;
    private readonly object _disposeSync = new();
    private Task? _disposeTask;
    private Action<string>? _removeLease;
    private ValueTask<IJSObjectReference> Module(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed.Value, this);
        return modules.GetContentModuleReference(ModulePath, cancellationToken);
    }
    public async ValueTask Initialize(CancellationToken cancellationToken = default) => _ = await Module(cancellationToken);
    public async ValueTask<bool> IsSupported(CancellationToken cancellationToken = default) =>
        await (await Module(cancellationToken)).InvokeAsync<bool>("isSupported", cancellationToken);
    public async ValueTask<IWebLockLease> Acquire(string name, bool shared = false, CancellationToken cancellationToken = default) =>
        (await Request(name, shared, false, cancellationToken))!;
    public ValueTask<IWebLockLease?> TryAcquire(string name, bool shared = false, CancellationToken cancellationToken = default) =>
        Request(name, shared, true, cancellationToken);
    private async ValueTask<IWebLockLease?> Request(string name, bool shared, bool ifAvailable, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.StartsWith('-'))
            throw new ArgumentException("Browser lock names cannot start with '-'.", nameof(name));
        CancellationToken lifetime = _lifetime.Token;
        using CancellationTokenSource? source = cancellationToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime) : null;
        CancellationToken linked = source?.Token ?? lifetime;
        IJSObjectReference module = await Module(linked);
        var lease = new WebLockLease(name, shared, module, _removeLease ??= RemoveLease);
        _leases.TryAdd(lease.Id, lease);
        try
        {
            try
            {
                linked.ThrowIfCancellationRequested();
                // Register before observing cancellation so cleanup cannot overtake creation in JavaScript.
                await module.InvokeVoidAsync("request", lease.Id, name, shared ? _true : _false, ifAvailable ? _true : _false, lease.Reference);
            }
            finally { lease.Registered.TrySetResult(); }
            bool acquired = await lease.Completion.Task.WaitAsync(linked);
            linked.ThrowIfCancellationRequested();
            if (acquired)
                return lease;
            await lease.DisposeAsync();
            return null;
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }
    private void RemoveLease(string id) => _leases.TryRemove(id, out _);

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
            return new ValueTask(_disposeTask ??= DisposeCore());
    }

    private async Task DisposeCore()
    {
        if (!_disposed.TrySetTrue())
            return;
        await _lifetime.CancelAsync();
        // Cached module references belong to DI, not to individual consumers.
        try
        {
            if (!_leases.IsEmpty)
            {
                var snapshot = _leases.Values;
                if (snapshot.Count == 1)
                    await snapshot.Single().DisposeAsync();
                else
                    await Task.WhenAll(snapshot.Select(static item => item.DisposeAsync().AsTask()));
            }
        }
        finally { _lifetime.Dispose(); }
    }
}