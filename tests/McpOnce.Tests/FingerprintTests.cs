using System.Text.Json;

namespace McpOnce.Tests;

public class FingerprintTests
{
    static IDictionary<string, JsonElement> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Fact]
    public void Same_arguments_in_another_order_or_spacing_match()
    {
        Assert.Equal(
            Fingerprint.Of("t", Args("""{"a":1,"b":{"y":[1,2],"x":"s"}}""")),
            Fingerprint.Of("t", Args("""{ "b" : { "x":"s", "y":[1, 2] }, "a" : 1 }""")));
    }

    [Fact]
    public void Number_spellings_of_the_same_value_match()
    {
        Assert.Equal(Fingerprint.Of("t", Args("""{"a":1}""")), Fingerprint.Of("t", Args("""{"a":1.0}""")));
    }

    [Theory]
    [InlineData("""{"a":1}""", """{"a":1e0}""")]
    [InlineData("""{"a":0.5}""", """{"a":5E-1}""")]
    [InlineData("""{"a":-0}""", """{"a":0}""")]
    public void Exponent_and_sign_spellings_match(string x, string y)
    {
        Assert.Equal(Fingerprint.Of("t", Args(x)), Fingerprint.Of("t", Args(y)));
    }

    [Theory]
    [InlineData("""{"a":12345678901234567890}""", """{"a":12345678901234567891}""")]
    [InlineData("""{"a":0.1234567890123456789}""", """{"a":0.1234567890123456788}""")]
    [InlineData("""{"a":100}""", """{"a":1}""")]
    public void Large_or_precise_numbers_that_differ_do_not_collide(string x, string y)
    {
        Assert.NotEqual(Fingerprint.Of("t", Args(x)), Fingerprint.Of("t", Args(y)));
    }

    [Theory]
    [InlineData("""{"a":2}""")]
    [InlineData("""{"a":"1"}""")]
    [InlineData("""{"a":1,"b":null}""")]
    [InlineData("""{"a":[1]}""")]
    public void Different_arguments_differ(string other)
    {
        Assert.NotEqual(Fingerprint.Of("t", Args("""{"a":1}""")), Fingerprint.Of("t", Args(other)));
    }

    [Fact]
    public void Same_arguments_to_another_tool_differ()
    {
        Assert.NotEqual(Fingerprint.Of("t1", Args("{}")), Fingerprint.Of("t2", Args("{}")));
    }

    [Fact]
    public void Array_order_matters()
    {
        Assert.NotEqual(Fingerprint.Of("t", Args("""{"a":[1,2]}""")), Fingerprint.Of("t", Args("""{"a":[2,1]}""")));
    }

    [Fact]
    public void Downstream_key_is_stable_and_distinct_per_caller_and_tool()
    {
        Assert.Equal(Fingerprint.Downstream("u1", "k", "t"), Fingerprint.Downstream("u1", "k", "t"));
        Assert.NotEqual(Fingerprint.Downstream("u1", "k", "t"), Fingerprint.Downstream("u2", "k", "t"));
        Assert.NotEqual(Fingerprint.Downstream("u1", "k", "t"), Fingerprint.Downstream("u1", "k", "t2"));
    }
}
