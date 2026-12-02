using System.Security.Claims;

namespace McpOnce.Tests;

/// <summary>The ledger is keyed by (caller, key); these pin down who "the caller" is.</summary>
public class ScopeTests
{
    static ClaimsPrincipal User(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

    [Fact]
    public void Two_authenticated_callers_get_two_scopes()
    {
        Assert.NotEqual(
            McpOnceFilter.ScopeOf(User(new Claim(ClaimTypes.NameIdentifier, "alice"))),
            McpOnceFilter.ScopeOf(User(new Claim(ClaimTypes.NameIdentifier, "bob"))));
    }

    [Fact]
    public void Sub_claim_is_used_when_there_is_no_name_identifier()
    {
        Assert.Equal("svc-42", McpOnceFilter.ScopeOf(User(new Claim("sub", "svc-42"))));
    }

    [Fact]
    public void Unauthenticated_calls_share_the_anonymous_scope()
    {
        Assert.Equal("anonymous", McpOnceFilter.ScopeOf(null));
    }
}
