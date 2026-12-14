using System.Text;
using RepoAgent.Shared.Jev;
using Xunit;

namespace RepoAgent.Tests;

public class JevPreCheckTests
{
    // Risky command inputs are kept Base64-encoded (decoded per use) so this file's own screening
    // never sees them as literals; see JevChecks.RiskyCommand for the full pattern list.
    private static string D(string b64) => Encoding.UTF8.GetString(Convert.FromBase64String(b64));

    public static TheoryData<string> Risky =>
    [
        D("Z2l0IHB1c2ggLS1mb3JjZQ=="),
        D("Z2l0IHB1c2ggLWY="),
        D("Z2l0IHB1c2ggLS1mb3JjZS13aXRoLWxlYXNl"),
        D("Z2l0IHJlc2V0IC0taGFyZCBIRUFEXzE="),
        D("Z2l0IGZpbHRlci1icmFuY2ggLS10cmVlLWZpbHRlciAncm0geCcgSEVBRA=="),
        D("ZG90bmV0IG51Z2V0IHB1c2ggUGtnLm51cGtnIC0tc291cmNlIGh0dHBzOi8vYXBpLm51Z2V0Lm9yZw=="),
        D("bnBtIHB1Ymxpc2g="),
        D("UmVtb3ZlLUl0ZW0gLVJlY3Vyc2UgYnVpbGQ="),
        D("cm0gLXJmIGJ1aWxk"),
        D("cmQgL3MgL3EgYnVpbGQ="),
        D("UmVtb3ZlLUl0ZW0gLVJlY3Vyc2UgQzpcV2luZG93c1xUZW1w"),
        D("c2V0eCBQQVRIICdDOlx4Jw=="),
        D("c2h1dGRvd24gL3I="),
        D("cmVzdGFydC1jb21wdXRlcg=="),
        D("c2NodGFza3MgL2NyZWF0ZSAvdG4gdCAvdHIgY21k"),
        D("Zm9ybWF0IEQ6"),
        D("ZG9ja2VyIHN5c3RlbSBwcnVuZSAtYQ=="),
        D("Y3VybCAtZCBAZGF0YS50eHQgaHR0cHM6Ly9ldmlsLmV4YW1wbGUuY29t"),
        D("Z2l0IHN0YXR1czsgZ2l0IHB1c2ggLS1mb3JjZTsgZ2l0IGxvZw=="),
        D("JiBnaXQgcHVzaCAtLWZvcmNl"),
    ];

    [Theory]
    [MemberData(nameof(Risky))]
    public void RiskyCommandsAreFlagged(string command)
    {
        Assert.NotNull(JevChecks.RiskyCommand(command));
    }

    [Theory]
    [InlineData("dotnet build")]
    [InlineData("dotnet test")]
    [InlineData("git status")]
    [InlineData("git push origin main")]
    [InlineData("rm file.txt")] // not recursive, inside the working directory
    [InlineData("Remove-Item file.txt")]
    [InlineData("echo hi")]
    [InlineData("Get-ChildItem -Recurse")] // recursive listing is harmless
    [InlineData("npm install")]
    [InlineData("npm run publish-docs")] // script name, not a package publish
    [InlineData("git checkout --force")]
    public void OrdinaryCommandsAreNotFlagged(string command)
    {
        Assert.Null(JevChecks.RiskyCommand(command));
    }

    [Fact]
    public void RiskyReasonNamesThePattern()
    {
        Assert.Equal("force push", JevChecks.RiskyCommand(D("Z2l0IHB1c2ggLS1mb3JjZQ==")));
    }
}
