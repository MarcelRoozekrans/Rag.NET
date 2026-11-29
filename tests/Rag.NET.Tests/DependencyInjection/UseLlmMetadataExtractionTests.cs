using Microsoft.Extensions.DependencyInjection;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.Tests.DependencyInjection;

public class UseLlmMetadataExtractionTests
{
    public static TheoryData<string> ReservedKeys()
    {
        var data = new TheoryData<string>();
        foreach (var key in ReservedMetadataKeys.All) data.Add(key);
        return data;
    }

    /// <summary>
    /// The framework writes these keys itself and the behaviour drops any the model returns, so a
    /// schema naming one would extract nothing for it. Failing at registration says so; dropping it
    /// silently at ingest time would not.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReservedKeys))]
    public void SchemaNamingAReservedKey_Throws(string key)
    {
        var services = new ServiceCollection();

        var ex = Assert.Throws<ArgumentException>(() => services.AddRagNet(rag =>
            rag.UseLlmMetadataExtraction([new AttributeInfo("topic", "Subject"), new AttributeInfo(key, "Reserved")])));

        Assert.Contains(key, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaWithoutReservedKeys_Registers()
    {
        var services = new ServiceCollection();

        services.AddRagNet(rag => rag.UseLlmMetadataExtraction([new AttributeInfo("topic", "Subject")]));

        Assert.Contains(services, d => d.ServiceType == typeof(Rag.NET.Models.Options.LlmMetadataExtractionOptions));
    }
}
