using System.Collections.Concurrent;

namespace Axiom.Core.Platform;

/// <summary>Holds secrets for this run only. Used when the system has no key store.</summary>
public sealed class MemorySecretStore(string reason) : ISecretStore
{
    private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

    internal bool IsEmpty => _values.IsEmpty;
    public bool IsPersistent => false;
    public string Status => reason + " Your key is kept in memory and must be entered again next time.";

    public bool Save(string name, string value)
    {
        if (string.IsNullOrEmpty(value))
            _values.TryRemove(name, out _);
        else
            _values[name] = value;
        return false;
    }

    public string? Load(string name) => _values.GetValueOrDefault(name);
}

/// <summary>
/// Tries the system's key store first. When it refuses, the value stays in memory: it is never written to a file.
/// </summary>
public abstract class SystemSecretStore : ISecretStore
{
    private readonly MemorySecretStore _memory = new(string.Empty);
    // The store may be asking the user for its password, for as long as they like. One request at a time, and of several
    // for the same key only the newest is carried out.
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, int> _newest = new(StringComparer.Ordinal);
    private int _saving;
    private string? _failure;

    public bool IsPersistent => _failure == null && _saving == 0;
    public string Status => _saving > 0
        ? $"Your key is not kept yet: {StoreName} has not answered and may be asking for its password. Until then it is in memory only."
        : _failure == null
        ? $"Your key is kept in {StoreName}."
        : $"{_failure} Your key is kept in memory and must be entered again next time.";

    protected abstract string StoreName { get; }

    /// <summary>These throw <see cref="SecretStoreException"/> when the system store cannot be used.</summary>
    protected abstract void SaveCore(string name, string value);
    protected abstract void DeleteCore(string name);
    protected abstract string? LoadCore(string name);

    public bool Save(string name, string value)
    {
        int turn = _newest.AddOrUpdate(name, 1, (_, last) => last + 1);
        // Usable at once, however long the store takes.
        _memory.Save(name, value);
        bool adds = !string.IsNullOrEmpty(value);
        if (adds)
            Interlocked.Increment(ref _saving);
        try
        {
            lock (_gate)
            {
                if (_newest[name] != turn)
                    return true; // A newer value is on its way.
                if (adds)
                    SaveCore(name, value);
                else
                    DeleteCore(name);
                if (_newest[name] == turn)
                    _memory.Save(name, string.Empty);
                Succeeded();
                return true;
            }
        }
        catch (SecretStoreException ex)
        {
            _failure = ex.Message;
            return false;
        }
        finally
        {
            if (adds)
                Interlocked.Decrement(ref _saving);
        }
    }

    public string? Load(string name)
    {
        if (_memory.Load(name) is string held)
            return held;
        try
        {
            lock (_gate)
            {
                if (_memory.Load(name) is string typed)
                    return typed; // While this waited for the store.
                string? value = LoadCore(name);
                Succeeded();
                return value;
            }
        }
        catch (SecretStoreException ex)
        {
            _failure = ex.Message;
            return null;
        }
    }

    // While a key is only in memory, a later request that works (for another key, or one that finds nothing in a locked
    // store) must not make the status say that it was kept.
    private void Succeeded()
    {
        if (_memory.IsEmpty)
            _failure = null;
    }
}

public sealed class SecretStoreException(string message) : Exception(message);
