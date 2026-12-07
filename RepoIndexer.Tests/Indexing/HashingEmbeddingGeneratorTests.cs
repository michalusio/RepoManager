using Microsoft.Extensions.AI;
using RepoIndexer.Indexing;
using Xunit;

namespace RepoIndexer.Tests.Indexing;

public class HashingEmbeddingGeneratorTests
{
    [Fact]
    public async Task SameInputProducesSameVector()
    {
        var gen = new HashingEmbeddingGenerator(64);
        var a = await gen.GenerateAsync(["hello world"]);
        var b = await gen.GenerateAsync(["hello world"]);

        Assert.Equal(a[0].Vector.ToArray(), b[0].Vector.ToArray());
    }

    [Fact]
    public async Task DifferentInputsProduceDifferentVectors()
    {
        var gen = new HashingEmbeddingGenerator(64);
        var a = await gen.GenerateAsync(["hello world"]);
        var b = await gen.GenerateAsync(["completely different text"]);

        Assert.NotEqual(a[0].Vector.ToArray(), b[0].Vector.ToArray());
    }

    [Fact]
    public async Task VectorLengthMatchesDimensions()
    {
        var gen = new HashingEmbeddingGenerator(128);
        var result = await gen.GenerateAsync(["some text"]);
        Assert.Equal(128, result[0].Vector.Length);
    }

    [Fact]
    public async Task EmptyInputProducesOneVectorPerElement()
    {
        var gen = new HashingEmbeddingGenerator(32);
        var result = await gen.GenerateAsync([]);
        Assert.Empty(result);
    }

    [Fact]
    public async Task EmptyStringProducesNonZeroVector()
    {
        var gen = new HashingEmbeddingGenerator(32);
        var result = await gen.GenerateAsync([""]);
        Assert.Equal(32, result[0].Vector.Length);
        // Should not be all zeros (cosine distance undefined for zero vector).
        Assert.Contains(result[0].Vector.ToArray(), x => x != 0f);
    }

    [Fact]
    public async Task CaseInsensitiveTokenisation()
    {
        var gen = new HashingEmbeddingGenerator(64);
        var lower = await gen.GenerateAsync(["hello world"]);
        var upper = await gen.GenerateAsync(["HELLO WORLD"]);

        Assert.Equal(lower[0].Vector.ToArray(), upper[0].Vector.ToArray());
    }

    [Fact]
    public async Task MultipleValuesAreProcessed()
    {
        var gen = new HashingEmbeddingGenerator(32);
        var result = await gen.GenerateAsync(["one", "two", "three"]);
        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void GetServiceReturnsSelfForOwnType()
    {
        var gen = new HashingEmbeddingGenerator(32);
        Assert.Same(gen, gen.GetService(typeof(HashingEmbeddingGenerator)));
    }

    [Fact]
    public void GetServiceReturnsNullForUnrelatedType()
    {
        var gen = new HashingEmbeddingGenerator(32);
        Assert.Null(gen.GetService(typeof(string)));
    }
}