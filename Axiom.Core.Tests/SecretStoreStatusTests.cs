using Axiom.Core.Platform;
using Xunit;

namespace Axiom.Core.Tests;

public sealed class SecretStoreStatusTests
{
    /// <summary>A store that refuses to write one key and answers every read with nothing, as a locked keyring may.</summary>
    private sealed class HalfLocked : SystemSecretStore
    {
        protected override string StoreName => "the test's store";
        protected override void SaveCore(string name, string value)
        {
            if (name == "refused")
                throw new SecretStoreException("No unlocked keyring was found.");
        }
        protected override void DeleteCore(string name) { }
        protected override string? LoadCore(string name) => null;
    }

    [Fact]
    public void AKeyThatIsOnlyInMemoryIsNeverCalledKept()
    {
        var store = new HalfLocked();
        Assert.False(store.Save("refused", "value"));
        Assert.Null(store.Load("another"));
        Assert.True(store.Save("other", "value"));
        Assert.False(store.IsPersistent);
        Assert.Contains("kept in memory", store.Status);
        Assert.Equal("value", store.Load("refused"));

        Assert.True(store.Save("refused", string.Empty)); // Removed: nothing is left in memory.
        Assert.True(store.IsPersistent);
    }

    /// <summary>A store that asks for its password and is answered when the test says so.</summary>
    private sealed class Asking : SystemSecretStore
    {
        public readonly ManualResetEventSlim Answered = new();
        public readonly Dictionary<string, string> Kept = [];
        public int Saves;
        protected override string StoreName => "the test's store";
        protected override void SaveCore(string name, string value)
        {
            Answered.Wait(TestContext.Current.CancellationToken);
            Interlocked.Increment(ref Saves);
            Kept[name] = value;
        }
        protected override void DeleteCore(string name) => Kept.Remove(name);
        protected override string? LoadCore(string name) => Kept.GetValueOrDefault(name);
    }

    [Fact]
    public async Task AKeyWorksWhileTheStoreStillAsksForItsPassword()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var store = new Asking();
        Task<bool> first = Task.Run(() => store.Save("key", "one"), token);
        while (store.IsPersistent) // Asking for the key before it is there would wait for the store too.
            await Task.Delay(10, token);
        Assert.Equal("one", store.Load("key")); // From memory: the store itself has not answered.
        Assert.False(store.IsPersistent);
        Assert.Contains("not kept yet", store.Status);

        Task<bool>[] later = [Task.Run(() => store.Save("key", "two"), token)];
        while (store.Load("key") != "two")
            await Task.Delay(10, token);
        store.Answered.Set();
        Assert.True(await first);
        Assert.True(await later[0]);
        Assert.Equal("two", store.Kept["key"]); // The older value never ends up on top.
        Assert.Equal("two", store.Load("key"));
        Assert.True(store.IsPersistent);
        Assert.Equal("Your key is kept in the test's store.", store.Status);
    }
}
