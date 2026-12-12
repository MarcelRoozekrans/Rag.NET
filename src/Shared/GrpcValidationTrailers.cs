using System.Text;
using Grpc.Core;
using Rag.NET.Models;

namespace Rag.NET.Remote;

/// <summary>
/// Carries a <see cref="RagError.ValidationFailed"/>'s failures from the gRPC service to the gRPC
/// client in the status trailers, so the client can return the same error the in-process pipeline
/// does (#1260). The status detail alone is prose for a person to read.
/// </summary>
/// <remarks>
/// This file lives in <c>src/Shared</c> and is linked into the gRPC service and the gRPC client, as
/// <c>RemoteOptionsGuard.cs</c> is, so the trailer format has one definition and no package gains a
/// public type. Each failure is one <see cref="Key"/> entry, in order: the property name, a line
/// feed, then the message, as UTF-8. A property name never holds a line feed; a message may.
/// </remarks>
internal static class GrpcValidationTrailers
{
    /// <summary>The trailer key; the <c>-bin</c> suffix lets a message hold any character.</summary>
    internal const string Key = "rag-validation-failure-bin";

    /// <summary>Writes one trailer entry per failure.</summary>
    internal static Metadata Write(IReadOnlyList<ValidationFailure> failures)
    {
        var trailers = new Metadata();
        foreach (var failure in failures)
            trailers.Add(Key, Encoding.UTF8.GetBytes($"{failure.PropertyName}\n{failure.ErrorMessage}"));
        return trailers;
    }

    /// <summary>
    /// Reads the failures back, or returns <see langword="null"/> when the trailers carry none,
    /// as for an <c>INVALID_ARGUMENT</c> that is not a validation failure.
    /// </summary>
    internal static IReadOnlyList<ValidationFailure>? Read(Metadata trailers)
    {
        List<ValidationFailure>? failures = null;
        foreach (var entry in trailers)
        {
            if (!entry.IsBinary || !string.Equals(entry.Key, Key, StringComparison.Ordinal))
                continue;

            var text = Encoding.UTF8.GetString(entry.ValueBytes);
            var split = text.IndexOf('\n', StringComparison.Ordinal);
            (failures ??= []).Add(split < 0
                ? new ValidationFailure(string.Empty, text)
                : new ValidationFailure(text[..split], text[(split + 1)..]));
        }

        return failures;
    }
}
