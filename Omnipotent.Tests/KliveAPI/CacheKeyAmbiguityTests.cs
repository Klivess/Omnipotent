using System.Collections.Specialized;
using System.Web;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Tests.KliveAPI;

/// <summary>
/// ResponseCache.BuildKey must be INJECTIVE over (route, canonical query, user): two different
/// query strings may never share one cache key.
///
/// Before the escaping fix, BuildKey appended the DECODED query keys and values verbatim with the
/// raw separators '&amp;', '=' and ',', so a percent-encoded separator inside a value forged the
/// key's structure and two different URLs collapsed onto one entry:
///
///     GET /route?a=x%26b%3D2   -> NVC a = "x&amp;b=2"       -> "GET|/route|a=x&amp;b=2|anon"
///     GET /route?a=x&amp;b=2     -> NVC a = "x", b = "2"     -> "GET|/route|a=x&amp;b=2|anon"
///
/// The stored 200 body of whichever URL missed first was then replayed for the other.
/// </summary>
public sealed class CacheKeyAmbiguityTests
{
    private static NameValueCollection Q(string query) => HttpUtility.ParseQueryString(query);

    // ── the worked collision ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void EncodedAmpersandAndEquals_InAValue_DoNotCollideWithTwoSeparateParams()
    {
        string encodedValue = ResponseCache.BuildKey("/route", Q("a=x%26b%3D2"), null);
        string twoParams = ResponseCache.BuildKey("/route", Q("a=x&b=2"), null);

        Assert.NotEqual(encodedValue, twoParams);

        // Pin the shape after the fix: the value's own separators are escaped, the query's real
        // separator is not.
        Assert.Equal("GET|/route|a=x%26b%3D2|anon", encodedValue);
        Assert.Equal("GET|/route|a=x&b=2|anon", twoParams);
    }

    // ── the same forgery through ',' and through a KEY name ──────────────────────────────────────

    [Fact]
    public void EncodedComma_InAValue_DoesNotCollideWithAMultiValueParam()
    {
        string commaInValue = ResponseCache.BuildKey("/route", Q("a=1%2C2"), null);
        string multiValue = ResponseCache.BuildKey("/route", Q("a=1&a=2"), null);

        Assert.NotEqual(commaInValue, multiValue);
        Assert.Equal("GET|/route|a=1%2C2|anon", commaInValue);
        Assert.Equal("GET|/route|a=1,2|anon", multiValue);
    }

    [Fact]
    public void EncodedSeparator_InAKeyName_DoesNotCollideWithAPlainQuery()
    {
        // "?a%3Db=2"  -> one param  named "a=b" holding "2"
        // "?a=b%3D2"  -> one param  named "a"   holding "b=2"
        // Both rendered as the same "a=b=2" before the fix.
        string nameWithEquals = ResponseCache.BuildKey("/route", Q("a%3Db=2"), null);
        string valueWithEquals = ResponseCache.BuildKey("/route", Q("a=b%3D2"), null);

        Assert.NotEqual(nameWithEquals, valueWithEquals);
        Assert.Equal("GET|/route|a%3Db=2|anon", nameWithEquals);
        Assert.Equal("GET|/route|a=b%3D2|anon", valueWithEquals);
    }

    [Fact]
    public void Pipe_InAValue_CannotReachTheKeySeparatorPosition()
    {
        // '|' is BuildKey's own field separator (route | query | user [| range]). A value carrying
        // one must stay inside its component, so the key still has exactly its 4 fields.
        string key = ResponseCache.BuildKey("/route", Q("a=x%7Cb"), null);

        Assert.Equal("GET|/route|a=x%7Cb|anon", key);
        Assert.Equal(4, key.Split('|').Length);
        Assert.NotEqual(key, ResponseCache.BuildKey("/route", Q("a=x"), null));
    }

    [Fact]
    public void Pipe_InAValue_CannotImitateTheUserSuffix()
    {
        // Before the fix "?a=x%7Canon" rendered "GET|/route|a=x|anon|anon"; escaping keeps the
        // user field where the user field belongs.
        string key = ResponseCache.BuildKey("/route", Q("a=x%7Canon"), null);

        Assert.Equal("GET|/route|a=x%7Canon|anon", key);
        Assert.NotEqual(key, ResponseCache.BuildKey("/route", Q("a=x"), "anon"));
    }

    // ── an adversarial table: every key must be distinct ─────────────────────────────────────────

    [Fact]
    public void AdversarialQueryStrings_AllProduceDistinctKeys()
    {
        string[] queries =
        {
            "a=x&b=2",
            "a=x%26b%3D2",
            "a=1%2C2",
            "a=1&a=2",
            "a=b%3D2",
            "a%3Db=2",
            "a=x%7Cb",
            "a=x%7Canon",
            "a=x%26b%3D2%26c%3D3",
            "a=x&b=2&c=3",
            "a=",
            "a",
            "",
            "a=1&b=1",
            // deliberately NOT "b=1&a=1": that is the SAME canonical query, pinned equal by
            // QueryOrder_StillDoesNotAffectKey below.
            "=1&a=2",
            "a=1&b",
            "b=a%3D1",
        };

        var keys = new List<string>();
        foreach (string q in queries)
        {
            string key = ResponseCache.BuildKey("/route", Q(q), null);
            Assert.DoesNotContain(key, keys);
            keys.Add(key);
        }
    }

    // ── regressions: canonical ordering, user suffix, unchanged shape for plain queries ──────────

    [Fact]
    public void QueryOrder_StillDoesNotAffectKey()
    {
        Assert.Equal(
            ResponseCache.BuildKey("/route", Q("b=2&a=1"), "user1"),
            ResponseCache.BuildKey("/route", Q("a=1&b=2"), "user1"));
    }

    [Fact]
    public void DifferentUsers_StillProduceDifferentKeys_AndNullMapsToAnon()
    {
        string one = ResponseCache.BuildKey("/route", Q("a=1"), "user1");
        string two = ResponseCache.BuildKey("/route", Q("a=1"), "user2");
        Assert.NotEqual(one, two);
        Assert.Equal(
            ResponseCache.BuildKey("/route", Q("a=1"), null),
            ResponseCache.BuildKey("/route", Q("a=1"), "anon"));
        Assert.Equal("GET|/route|a=1|user1", one);
    }

    [Fact]
    public void RouteCasing_IsStillNormalized()
    {
        Assert.Equal(
            ResponseCache.BuildKey("/Route", Q("a=1"), "user1"),
            ResponseCache.BuildKey("/route", Q("a=1"), "user1"));
    }

    [Fact]
    public void KeyShape_ForPlainQueries_IsUnchanged()
    {
        // Nothing a normal caller sends moves: unreserved characters are not escaped by
        // Uri.EscapeDataString, so existing keys keep their exact pre-fix text.
        Assert.Equal("GET|/route|a=1&b=2|user1", ResponseCache.BuildKey("/route", Q("a=1&b=2"), "user1"));
        Assert.Equal("GET|/route|a=1,2|anon", ResponseCache.BuildKey("/route", Q("a=1&a=2"), null));
        Assert.Equal("GET|/x||anon", ResponseCache.BuildKey("/x", null, null));
        Assert.Equal("GET|/x||anon", ResponseCache.BuildKey("/x", null, "anon"));
        // An empty VALUE is still the empty component ("?a=").
        Assert.Equal("GET|/route|a=|anon", ResponseCache.BuildKey("/route", Q("a="), null));
        // A valueless "?a" is parsed by HttpUtility into the NULL key holding "a"; that legacy
        // rendering is preserved as-is (empty key component, then the value).
        Assert.Equal("GET|/route|=a|anon", ResponseCache.BuildKey("/route", Q("a"), null));
        // A value that needs no escaping keeps its case.
        Assert.Equal("GET|/route|id=ABC|anon", ResponseCache.BuildKey("/route", Q("id=ABC"), null));
    }

    [Fact]
    public void RangeSuffix_StillSeparatesRangedFromFullRequests()
    {
        string full = ResponseCache.BuildKey("/KliveCloud/StreamVideo", null, "user1", null);
        string ranged = ResponseCache.BuildKey("/KliveCloud/StreamVideo", null, "user1", "bytes=200-400");

        Assert.NotEqual(full, ranged);
        Assert.Equal("GET|/klivecloud/streamvideo||user1", full);
        Assert.Equal("GET|/klivecloud/streamvideo||user1|range=bytes=200-400", ranged);
    }
}
