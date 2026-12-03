using System.IO.Hashing;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace RepoIndexer.Indexing;

/// <summary>
/// Offline, deterministic "embedding": hashed bag of identifier tokens. Not semantic at all — exists so the
/// pipeline can be run and tested without a model server (Indexer:Embedding:Provider = "Hashing").
/// </summary>
public sealed partial class HashingEmbeddingGenerator(int dimensions) : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var text in values)
        {
            var v = new float[dimensions];
            foreach (Match m in Token().Matches(text))
            {
                var h = XxHash32.HashToUInt32(Encoding.UTF8.GetBytes(m.Value.ToLowerInvariant()));
                v[h % (uint)dimensions] += (h & 0x80000000) == 0 ? 1f : -1f;
            }
            var norm = MathF.Sqrt(v.Sum(x => x * x));
            if (norm > 0) for (var i = 0; i < v.Length; i++) v[i] /= norm;
            else v[0] = 1f; // cosine distance is undefined for the zero vector
            result.Add(new Embedding<float>(v));
        }
        return Task.FromResult(result);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]{1,}")]
    private static partial Regex Token();
}
