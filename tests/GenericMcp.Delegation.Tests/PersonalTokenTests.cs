using System.Text.Json;
using GenericMcp.Delegation;
using Microsoft.Extensions.Configuration;

namespace GenericMcp.Delegation.Tests;

public sealed class PersonalTokenTests
{
    private const string Resource = "https://gateway.invalid/mcp";
    private static PersonalKeys Keys(string environment = "lab", char active = 'a', char? previous = null,
        string resource = Resource) => new(new Settings(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> {
                ["PAT_ENVIRONMENT"] = environment, ["RESOURCE"] = resource,
                ["PAT_HMAC_KEY"] = new string(active, 64),
                ["PAT_PREVIOUS_HMAC_KEY"] = previous == null ? null : new string(previous.Value,64)
            }).Build()));

    [Fact]
    public void PatIsUniqueCanonicalAndBoundToEnvironmentResourceAndSecret()
    {
        var keys = Keys();
        var a = keys.Generate();
        var b = keys.Generate();
        var row = new PersonalKeys.Proof("subject",a.Verifier,a.KeyId);
        Assert.Equal(a.Id,PersonalKeys.Parse(a.Token));
        Assert.NotEqual(a.Token,b.Token);
        Assert.DoesNotContain(a.Token,row.ToString());
        Assert.Equal(row,keys.Verify(a.Token,row));
        Assert.Equal(401,Assert.Throws<Rejected>(()=>keys.Verify(b.Token,row)).Status);
        Assert.Equal(401,Assert.Throws<Rejected>(()=>keys.Verify(a.Token,null)).Status);
        Assert.Throws<Rejected>(()=>Keys("other").Verify(a.Token,row));
        Assert.Throws<Rejected>(()=>Keys(resource:Resource+"/other").Verify(a.Token,row));
        Assert.Throws<Rejected>(()=>keys.Verify(a.Token,row with {Verifier=b.Verifier}));
        Assert.Throws<Rejected>(()=>keys.Verify(a.Token,row with {KeyId="unknown"}));
    }

    [Fact]
    public void KeyTransitionKeepsExistingTokensOnlyWhileTheirKeyIsConfigured()
    {
        var old = Keys().Generate();
        var row = new PersonalKeys.Proof("p",old.Verifier,old.KeyId);
        var next = Keys(active:'b',previous:'a');
        Assert.Equal(row,next.Verify(old.Token,row));
        Assert.NotEqual(old.KeyId,next.Generate().KeyId);
        Assert.Throws<Rejected>(()=>Keys(active:'b').Verify(old.Token,row));
    }

    [Fact]
    public void RejectAliasesWrongLengthsAndUnknownVersions()
    {
        var token = Keys().Generate().Token;
        foreach (var input in new[] {"",token[1..], token + "\n", token + " ", token.ToUpperInvariant(),
            token.Replace("v1_", "v2_"), token.Replace(".", "_"), token[..^1] + "Z"})
            Assert.Equal(401, Assert.Throws<Rejected>(()=>PersonalKeys.Parse(input)).Status);
    }

    private static readonly Decision Live = new(new(StringComparer.Ordinal)
        {"generic__list_tables","generic__get_items","review__check"}, ["public.items","public.other"], 6);
    private static readonly TokenRight[] Rights =
        [new("generic__list_tables",["public.other"]),new("review__check",["public.items"])];

    [Fact]
    public void NestedAuthorizationCannotAuthorizeDirectReadsOrEnlargeMetadata()
    {
        var catalog = TokenRight.Restrict(Live,Rights,null);
        Assert.Equal(6,catalog.Epoch);
        Assert.Equal(2,catalog.Tools.Count);
        Assert.DoesNotContain("generic__get_items",catalog.Tools);
        Assert.Empty(TokenRight.Restrict(Live,Rights,"generic__get_items").Tools);
        Assert.Equal(["public.other"], TokenRight.Restrict(Live,Rights,"generic__list_tables").Resources);
        Assert.Equal(["public.items"],TokenRight.Restrict(Live,Rights,"review__check").Resources);
        Assert.Empty(TokenRight.Restrict(Live with {Resources=["public.other"]},Rights,"review__check").Tools);
        Assert.Empty(TokenRight.Restrict(Live with {Tools=[]},Rights,null).Tools);
    }

    [Fact]
    public void DenyUnknownEmptyAndMixedGrants()
    {
        TokenRight.Validate(Rights,Rights);
        foreach (var rights in new TokenRight[][] {
            [], [Rights[0],Rights[0]], [new("*",["public.items"])], [new("review__check",[])],
            [new("review__check",["*"])], [new("review__check",["public.items","public.other"])],
            [new("review__check",["public.items","public.items"])],
            [new("generic__list_tables",["public.items"])]})
            Assert.Throws<Rejected>(()=>TokenRight.Validate(rights,Rights));
    }

    [Fact]
    public void NestedResourceIsResolvedFromTheApprovedEdge()
    {
        var release = new ReleasePolicy("r","generic.read",
            [new("generic__get_items","row.get","public.items",["generic.read"],"id")],
            [new("review","review-mcp","review__check","review.read","item","get_items",
                To:"id", WorkloadKeyRef:"REVIEW_WORKLOAD_KEY")], 1);
        release.Validate();
        var right = Assert.Single(TokenRight.Available(release,Live), t => t.Name == "review__check");
        Assert.Equal(["public.items"],right.Resources);
        Assert.DoesNotContain("generic__get_items",TokenRight.Restrict(Live,[right],null).Tools);
    }

    [Theory]
    [InlineData("""{"name":"x","resources":["public.items"],"owner":"p"}""")]
    [InlineData("""{"name":"x","name":"y","resources":["public.items"]}""")]
    [InlineData("""{"name":"x","resources":null}""")]
    public void StrictControlContractsRejectInjectedFields(string json)
    {
        Assert.Throws<JsonException>(()=>JsonSerializer.Deserialize<TokenRight>(json,ReleasePolicy.Json));
    }
}
