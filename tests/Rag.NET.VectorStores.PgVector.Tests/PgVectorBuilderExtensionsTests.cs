using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Xunit;

namespace Rag.NET.PgVector.Tests;

public class PgVectorBuilderExtensionsTests
{
    private static IServiceProvider BuildProvider() =>
        new ServiceCollection()
            .AddRagNet(rag => rag.UsePgVector("Host=localhost;Database=test"))
            .BuildServiceProvider();

    [Fact]
    public void UsePgVector_RegistersIVectorStore()
    {
        var provider = BuildProvider();

        var store = provider.GetRequiredService<IVectorStore>();

        Assert.IsType<PgVectorStore>(store);
    }

    [Fact]
    public void UsePgVector_RegistersICollectionManageable()
    {
        var provider = BuildProvider();

        var manageable = provider.GetRequiredService<ICollectionManageable>();

        Assert.IsType<PgVectorStore>(manageable);
    }

    [Fact]
    public void UsePgVector_BothInterfacesResolveSameInstance()
    {
        var provider = BuildProvider();

        var store = provider.GetRequiredService<IVectorStore>();
        var manageable = provider.GetRequiredService<ICollectionManageable>();

        Assert.Same(store, manageable);
    }

    /// <summary>
    /// Pins what the README and the vector stores guide promise: net11.0 takes Npgsql 11, which
    /// rejects the removed multiplexing keys while UsePgVector runs, and net10.0 stays on Npgsql 10,
    /// which accepts them. The error names the key, so a user can tell what to remove.
    /// </summary>
    [Theory]
    [InlineData("Multiplexing=false", "multiplexing")]
    [InlineData("Write Coalescing Buffer Threshold Bytes=1000", "write coalescing buffer threshold bytes")]
    public void UsePgVector_WithAKeyNpgsql11Removed_ThrowsOnNet11AndWorksOnNet10(string key, string named)
    {
        var services = new ServiceCollection();

        void Register() => services.AddRagNet(rag => rag.UsePgVector("Host=localhost;Database=test;" + key));

#if NET11_0_OR_GREATER
        var ex = Assert.Throws<ArgumentException>(Register);
        Assert.Contains(named, ex.Message, StringComparison.OrdinalIgnoreCase);
#else
        Register();
        Assert.NotNull(services.BuildServiceProvider().GetRequiredService<IVectorStore>());
        Assert.NotEmpty(named);
#endif
    }
}
