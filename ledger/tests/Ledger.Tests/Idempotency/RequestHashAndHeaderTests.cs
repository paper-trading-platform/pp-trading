using System.Text.Json;
using Ledger.Api.Infrastructure.Idempotency;
using Microsoft.Extensions.Primitives;

namespace Ledger.Tests.Idempotency;

public class RequestHashAndHeaderTests
{
    private static string Hash(string json, string operation = "POST /orders") => RequestHasher.Hash(operation, JsonDocument.Parse(json).RootElement);

    [Fact]
    public void The_same_content_in_another_order_or_layout_has_the_same_hash()
    {
        var a = Hash("""{"type":"market","symbol":"BTCUSDT","side":"buy","quantity":"0.12345678"}""");
        Assert.Equal(a, Hash("""{ "quantity": "0.12345678", "side": "buy", "symbol": "BTCUSDT", "type": "market" }"""));
        Assert.Equal(a, Hash("{\n  \"side\":\"buy\",\n  \"type\":\"market\",\n  \"symbol\":\"BTCUSDT\",\n  \"quantity\":\"0.12345678\"\n}"));
        Assert.Matches("^[0-9a-f]{64}$", a);
    }

    [Theory]
    [InlineData("""{"quantity":"0.12345679","side":"buy","symbol":"BTCUSDT","type":"market"}""")] // a value
    [InlineData("""{"quantity":"0.12345678","side":"sell","symbol":"BTCUSDT","type":"market"}""")]
    [InlineData("""{"quantity":"0.12345678","side":"buy","symbol":"BTCUSDT","type":"market","limitPrice":"1.00000000"}""")] // an added property
    [InlineData("""{"quantity":"0.12345678","side":"buy","symbol":"BTCUSDT"}""")] // a removed one
    [InlineData("""{"quantity":0.12345678,"side":"buy","symbol":"BTCUSDT","type":"market"}""")] // a number instead of a string
    [InlineData("""{"quantity":"0.12345678","side":"buy","symbol":"btcusdt","type":"market"}""")] // case
    public void Any_change_of_the_content_has_another_hash(string other) =>
        Assert.NotEqual(Hash("""{"type":"market","symbol":"BTCUSDT","side":"buy","quantity":"0.12345678"}"""), Hash(other));

    [Fact]
    public void Nested_content_is_sorted_too_and_array_order_counts()
    {
        Assert.Equal(Hash("""{"a":{"x":1,"y":2},"b":[1,2]}"""), Hash("""{"b":[1,2],"a":{"y":2,"x":1}}"""));
        Assert.NotEqual(Hash("""{"b":[1,2]}"""), Hash("""{"b":[2,1]}"""));
    }

    [Fact]
    public void A_string_that_looks_like_structure_cannot_collide_with_the_structure()
    {
        Assert.NotEqual(Hash("""{"a":"b","c":"d"}"""), Hash("""{"a":"b\",\"c\":\"d"}"""));
    }

    [Theory]
    [InlineData("abcdefgh")]
    [InlineData("A1b2C3d4_-x")]
    [InlineData("a3f9c1d2-7b4e-4f1a-9c3d-2e5f6a7b8c9d")]
    public void A_good_key_is_read(string key)
    {
        Assert.True(IdempotencyHeader.TryRead(new StringValues(key), out var read));
        Assert.Equal(key, read);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abcdefg")] // 7
    [InlineData("has space1")]
    [InlineData("slash/slash1")]
    [InlineData("dot.dot.dot1")]
    [InlineData("key\n12345678")] // a trailing newline must not slip through a $ anchor
    [InlineData("ключ-ключ-ключ")]
    public void A_bad_key_is_refused(string key) => Assert.False(IdempotencyHeader.TryRead(new StringValues(key), out _));

    [Fact]
    public void The_length_limits_are_128_and_8()
    {
        Assert.True(IdempotencyHeader.TryRead(new StringValues(new string('a', 128)), out _));
        Assert.False(IdempotencyHeader.TryRead(new StringValues(new string('a', 129)), out _));
    }

    [Fact]
    public void No_header_or_two_headers_are_refused()
    {
        Assert.False(IdempotencyHeader.TryRead(StringValues.Empty, out _));
        Assert.False(IdempotencyHeader.TryRead(new StringValues(["abcdefgh12", "abcdefgh34"]), out _));
        Assert.False(IdempotencyHeader.TryRead(new StringValues("abcdefgh12,abcdefgh34"), out _)); // folded into one value with a comma
    }
}
