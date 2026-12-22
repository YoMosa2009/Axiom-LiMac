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
    private string? _failure;

    public bool IsPersistent => _failure == null;
    public string Status => _failure == null
        ? $"Your key is kept in {StoreName}."
        : $"{_failure} Your key is kept in memory and must be entered again next time.";

    protected abstract string StoreName { get; }

    /// <summary>These throw <see cref="SecretStoreException"/> when the system store cannot be used.</summary>
    protected abstract void SaveCore(string name, string value);
    protected abstract void DeleteCore(string name);
    protected abstract string? LoadCore(string name);

    public bool Save(string name, string value)
    {
        try
        {
            if (string.IsNullOrEmpty(value))
                DeleteCore(name);
            else
                SaveCore(name, value);
            _memory.Save(name, string.Empty);
            Succeeded();
            return true;
        }
        catch (SecretStoreException ex)
        {
            _failure = ex.Message;
            _memory.Save(name, value);
            return false;
        }
    }

    public string? Load(string name)
    {
        if (_memory.Load(name) is string held)
            return held;
        try
        {
            string? value = LoadCore(name);
            Succeeded();
            return value;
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
