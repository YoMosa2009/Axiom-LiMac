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
}
