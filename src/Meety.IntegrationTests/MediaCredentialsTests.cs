using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Meety.IntegrationTests;

/// <summary>Media credentials for other applications' own clients: who gets them, for whom, and what
/// asking leaves behind (nothing). What LiveKit then does with them: src/Meety.E2E.</summary>
public sealed class MediaCredentialsTests
{
    private const string Key = IntegrationApiTests.Key;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MeetyFactory Factory()
    {
        MeetyFactory factory = ScheduledMeetingTests.Factory();
        factory.Overrides["Meety:Integration:ApiKeys:0"] = Key;
        return factory;
    }

    private static HttpClient Caller(MeetyFactory factory, string key = Key)
    {
        HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private static async Task<string> StartAsync(HttpClient client)
    {
        using HttpResponseMessage response = await client.PostAsync(new Uri("/integration/v1/meetings", UriKind.Relative), null, Ct);
        return (await BodyAsync(response)).GetProperty("key").GetString()!;
    }

    private static Task<HttpResponseMessage> AskAsync(HttpClient client, string key, object body) =>
        client.PostAsJsonAsync(new Uri($"/integration/v1/meetings/{key}/media-credentials", UriKind.Relative), body, Ct);

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> ClaimsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument claims = TestJwt.Payload((await BodyAsync(response)).GetProperty("accessToken").GetString()!);
        return claims.RootElement.Clone();
    }

    private static async Task<string> IdentityAsync(HttpClient client, string key, object body)
    {
        using HttpResponseMessage response = await AskAsync(client, key, body);
        return (await ClaimsAsync(response)).GetProperty("sub").GetString()!;
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(type, (await BodyAsync(response)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task RunningMeeting_GivesAddressTokenAndDuration_ThatNobodyMayCache()
    {
        using MeetyFactory factory = Factory();
        using HttpClient client = Caller(factory);
        string key = await StartAsync(client);

        using HttpResponseMessage response = await AskAsync(client, key, new { displayName = "  Alice Berg ", participant = "caller" });

        Assert.True(response.Headers.CacheControl!.NoStore);
        JsonElement body = await BodyAsync(response);
        Assert.Equal(["serverUrl", "accessToken", "expiresInSeconds"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(MeetyFactory.LiveKitPublicUrl, body.GetProperty("serverUrl").GetString());
        Assert.Equal(300, body.GetProperty("expiresInSeconds").GetInt32());
        JsonElement claims = await ClaimsAsync(response);
        Assert.Equal("Alice Berg", claims.GetProperty("name").GetString());
        Assert.Equal(factory.Rooms.Names.Single(), claims.GetProperty("video").GetProperty("room").GetString());
        Assert.DoesNotContain("caller", claims.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SameParticipant_IsTheSameForLiveKit_AlsoAtOnceAndFromAnotherServer()
    {
        using MeetyFactory factory = Factory();
        using HttpClient client = Caller(factory);
        string key = await StartAsync(client);
        object alice = new { displayName = "Alice", participant = "alice" };

        string[] identities = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => IdentityAsync(client, key, alice)));

        string identity = Assert.Single(identities.Distinct());
        Assert.Equal(identity, await IdentityAsync(client, key, new { displayName = "Alice B", participant = "alice" }));
        Assert.NotEqual(identity, await IdentityAsync(client, key, new { displayName = "Alice", participant = "bob" }));
        Assert.NotEqual(identity, await IdentityAsync(client, await StartAsync(client), alice));

        using MeetyFactory second = Factory();
        using HttpClient secondClient = Caller(second);
        await second.Rooms.CreateRoomAsync(Meety.Server.Conferences.RoomName.For(key), Ct);
        Assert.Equal(identity, await IdentityAsync(secondClient, key, alice));
    }

    [Fact]
    public async Task WithoutParticipant_EveryAnswerIsForSomebodyElse()
    {
        using MeetyFactory factory = Factory();
        using HttpClient client = Caller(factory);
        string key = await StartAsync(client);

        Assert.NotEqual(
            await IdentityAsync(client, key, new { displayName = "Alice" }),
            await IdentityAsync(client, key, new { displayName = "Alice", participant = (string?)null }));
    }

    [Fact]
    public async Task FullMeeting_RefusesAFurtherParticipant_NotTheOneInside()
    {
        using MeetyFactory factory = Factory();
        using HttpClient client = Caller(factory);
        string key = await StartAsync(client);
        object alice = new { displayName = "Alice", participant = "alice" };
        factory.Rooms.Inside.Add(await IdentityAsync(client, key, alice));
        Assert.Equal(0, factory.Rooms.ParticipantQuestions); // asked only when it matters
        (factory.Rooms.Participants, factory.Rooms.MaxParticipants) = (2, 2);

        using HttpResponseMessage inside = await AskAsync(client, key, alice);
        using HttpResponseMessage further = await AskAsync(client, key, new { displayName = "Bob", participant = "bob" });
        using HttpResponseMessage unnamed = await AskAsync(client, key, new { displayName = "Alice" });

        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
        await AssertProblemAsync(further, HttpStatusCode.Conflict, "urn:meety:conference-full");
        await AssertProblemAsync(unnamed, HttpStatusCode.Conflict, "urn:meety:conference-full");
    }

    [Fact]
    public async Task OnlyRunningMeetings_AndNothingIsStarted()
    {
        using MeetyFactory factory = Factory();
        using HttpClient client = Caller(factory);
        object alice = new { displayName = "Alice" };
        DateTimeOffset now = factory.Time.GetUtcNow();
        using HttpResponseMessage planned = await client.PostAsJsonAsync(
            new Uri("/integration/v1/scheduled-meetings", UriKind.Relative), new { startsAt = now, endsAt = now.AddHours(1), opensAt = now }, Ct);
        string scheduled = (await BodyAsync(planned)).GetProperty("key").GetString()!;

        foreach (string key in (string[])[Meety.Server.Conferences.InvitationKey.Create(), scheduled, scheduled[..^2], "no-key"])
        {
            using HttpResponseMessage response = await AskAsync(client, key, alice);
            await AssertProblemAsync(response, HttpStatusCode.NotFound, "urn:meety:conference-not-found");
        }

        Assert.Equal(0, factory.Rooms.Count);

        // Once somebody has started it from its link, the planned meeting is one like any other.
        using HttpClient browser = factory.CreateBrowserClient();
        (await browser.PutAsJsonAsync(new Uri("/api/identity", UriKind.Relative), new { displayName = "Host" }, Ct)).Dispose();
        (await browser.PostAsync(new Uri($"/api/conferences/{scheduled}/join", UriKind.Relative), null, Ct)).Dispose();
        using HttpResponseMessage running = await AskAsync(client, scheduled, alice);
        Assert.Equal(factory.Rooms.Names.Single(), (await ClaimsAsync(running)).GetProperty("video").GetProperty("room").GetString());
    }

    [Theory]
    [InlineData("""{}""", "urn:meety:display-name-required")]
    [InlineData("""{"displayName":" "}""", "urn:meety:display-name-required")]
    [InlineData("""{"displayName":"a\u202Eb"}""", "urn:meety:invalid-display-name")]
    [InlineData("""{"displayName":"Alice","participant":""}""", "urn:meety:invalid-participant")]
    [InlineData("""{"displayName":"Alice","participant":"a\u0000b"}""", "urn:meety:invalid-participant")]
    [InlineData("""{"displayName":7}""", null)]
    [InlineData("null", null)]
    [InlineData("{", null)]
    public async Task InvalidBodies_Are400_AndLiveKitIsNotAsked(string json, string? type)
    {
        using MeetyFactory factory = Factory();
        using HttpClient client = Caller(factory);
        string key = await StartAsync(client);
        int calls = factory.Rooms.Calls;

        using StringContent content = new(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(new Uri($"/integration/v1/meetings/{key}/media-credentials", UriKind.Relative), content, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        JsonElement body = await BodyAsync(response);
        if (type is not null)
        {
            Assert.Equal(type, body.GetProperty("type").GetString());
        }

        Assert.Equal(calls, factory.Rooms.Calls);
    }

    [Fact]
    public async Task WrongKey_Is401_LiveKitDown_Is503_AndTooManyAtOnce_IsBusy()
    {
        using MeetyFactory factory = Factory();
        using HttpClient client = Caller(factory);
        using HttpClient stranger = Caller(factory, "wrong-" + Key);
        string key = await StartAsync(client);
        object alice = new { displayName = "Alice", participant = "alice" };

        using HttpResponseMessage refused = await AskAsync(stranger, key, alice);
        (factory.Rooms.Participants, factory.Rooms.MaxParticipants) = (2, 2);
        factory.Rooms.Unavailable = true;
        using HttpResponseMessage down = await AskAsync(client, key, alice);

        await AssertProblemAsync(refused, HttpStatusCode.Unauthorized, "urn:meety:api-key-invalid");
        await AssertProblemAsync(down, HttpStatusCode.ServiceUnavailable, "urn:meety:media-unavailable");

        using MeetyFactory small = Factory();
        small.UpstreamPermits = 1;
        using HttpClient smallClient = Caller(small);
        string smallKey = await StartAsync(smallClient);
        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        small.Rooms.BeforeLookup = () =>
        {
            asked.TrySetResult();
            return answer.Task;
        };
        Task<HttpResponseMessage> first = AskAsync(smallClient, smallKey, alice);
        await asked.Task.WaitAsync(Ct);
        using HttpResponseMessage busy = await AskAsync(smallClient, smallKey, alice);
        answer.SetResult();

        await AssertProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "urn:meety:server-busy");
        Assert.NotNull(busy.Headers.RetryAfter);
        using HttpResponseMessage served = await first;
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
    }

    [Fact]
    public async Task WithoutIntegrationKeys_TheOperationDoesNotExist()
    {
        using MeetyFactory factory = new();
        using HttpClient client = Caller(factory);

        using HttpResponseMessage response = await AskAsync(client, Meety.Server.Conferences.InvitationKey.Create(), new { displayName = "Alice" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, factory.Rooms.Calls);
    }

    [Fact]
    public async Task Logs_HaveNoNameParticipantKeyAddressOrToken()
    {
        using MeetyFactory factory = Factory();
        using HttpClient client = Caller(factory);
        string key = await StartAsync(client);
        object somebody = new { displayName = "Unmistakable Name", participant = "unmistakable-participant" };

        using HttpResponseMessage given = await AskAsync(client, key, somebody);
        string token = (await BodyAsync(given)).GetProperty("accessToken").GetString()!;
        string identity = (await ClaimsAsync(given)).GetProperty("sub").GetString()!;
        (factory.Rooms.Participants, factory.Rooms.MaxParticipants) = (2, 2);
        (await AskAsync(client, key, somebody)).Dispose();
        (await AskAsync(client, key, new { displayName = "Unmistakable\u202E", participant = "unmistakable-participant" })).Dispose();
        factory.Rooms.Unavailable = true;
        (await AskAsync(client, key, somebody)).Dispose();

        string all = string.Join('\n', factory.Logs.Records);
        Assert.Contains("Join token issued", all, StringComparison.Ordinal);
        foreach (string secret in (string[])["nmistakable", key, token, token.Split('.')[2], identity, MeetyFactory.LiveKitPublicUrl, MeetyFactory.LiveKitApiSecret])
        {
            Assert.DoesNotContain(secret, all, StringComparison.Ordinal);
        }
    }
}
