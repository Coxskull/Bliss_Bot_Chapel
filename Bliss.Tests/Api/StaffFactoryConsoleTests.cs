using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace Bliss.Tests.Api;

// #983 Mission Control Factory view: staff-only, read-only, fixed allowlist, existing read channel, nothing stored.
public sealed class StaffFactoryConsoleTests
{
    private const string Authority = "https://issuer.example";
    private const string Token = "test-channel-token-not-a-secret-0123456789";
    private const string ReceiptId = "f63c329c-d45d-421b-a3f5-a02b0f842ccb";

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Requests.Add(request); return Task.FromResult(answer(request)); }
    }
    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (StaffFactoryConsoleController Controller, DefaultHttpContext Context, Stub Stub) Build(string subject, string? token,
        Func<HttpRequestMessage, HttpResponseMessage>? answer = null)
    {
        var options = new BlissAuthenticationOptions { Enabled = true, SupabaseEnabled = true, Authority = Authority, StaffCreativeReadinessRequested = true,
            ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"] };
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", subject), new Claim("roles", "bliss.operator", ClaimValueTypes.String, Authority, Authority)], "test", "name", "roles")) };
        var stub = new Stub(answer ?? (_ => Json("""{"schema":"alpha.mission-productivity/v1","summary":{"queued":2,"verified":1}}""")));
        var reader = new FactoryConsoleReader(new HttpClient(stub) { BaseAddress = new Uri("https://factory.example.test/") });
        var settings = new Dictionary<string, string?>(); if (token is not null) settings["FACTORY_CHANNEL_TOKEN_BLISS"] = token;
        var controller = new StaffFactoryConsoleController(options, new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), reader)
        { ControllerContext = new ControllerContext { HttpContext = context } };
        return (controller, context, stub);
    }
    private static int Status(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200, StatusCodeResult s => s.StatusCode, _ => throw new InvalidOperationException(result.GetType().Name)
    };

    [Theory]
    [InlineData("/api/internal/factory-console/productivity", true)]
    [InlineData("/api/internal/factory-console/missions-preview", true)]
    [InlineData("/api/internal/factory-console/commercial-desk", true)]
    [InlineData("/api/internal/factory-console/mission-receipts/" + ReceiptId, true)]
    [InlineData("/api/internal/factory-console/mission-receipts/F63C329C-D45D-421B-A3F5-A02B0F842CCB", false)]
    [InlineData("/api/internal/factory-artwork", false)]
    [InlineData("/api/internal/creative-preparation/queue", false)]
    [InlineData("/api/internal/factory-console-x/productivity", false)]
    public void Gate_admits_only_console_reads_under_the_factory_console_prefix(string path, bool allowed)
    {
        Assert.Equal(allowed, PublicAdvertiserRegistrationGate.StaffConsoleReadPath("GET", path));
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleReadPath("POST", path));
        Assert.False(PublicAdvertiserRegistrationGate.StaffConsoleWritePath("POST", path));
    }

    [Fact]
    public async Task Non_staff_is_refused_before_any_network_call()
    {
        var (controller, context, stub) = Build("customer", Token);
        Assert.Equal(403, Status(await controller.Reading("productivity", CancellationToken.None)));
        Assert.Equal("private, no-store", context.Response.Headers.CacheControl.ToString());
        Assert.Empty(stub.Requests);
    }

    [Theory]
    [InlineData("inspection")]
    [InlineData("missions")]
    [InlineData("ad-jobs")]
    [InlineData("../owner/missions")]
    public async Task Readings_outside_the_allowlist_are_not_found_and_never_forwarded(string reading)
    {
        var (controller, _, stub) = Build("staff", Token);
        Assert.Equal(404, Status(await controller.Reading(reading, CancellationToken.None)));
        Assert.Equal(404, Status(await controller.MissionReceipt("not-a-uuid", CancellationToken.None)));
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task Missing_channel_credential_fails_closed()
    {
        var (controller, _, stub) = Build("staff", null);
        Assert.Equal(503, Status(await controller.Reading("productivity", CancellationToken.None)));
        Assert.Empty(stub.Requests);
    }

    [Theory]
    [InlineData("productivity", "https://factory.example.test/owner/mission-productivity")]
    [InlineData("missions-preview", "https://factory.example.test/owner/missions/preview")]
    [InlineData("commercial-desk", "https://factory.example.test/owner/commercial-desk")]
    public async Task Staff_reading_uses_the_exact_route_and_bearer_channel_and_wraps_the_payload(string reading, string url)
    {
        var (controller, _, stub) = Build("staff", Token);
        var result = Assert.IsType<OkObjectResult>(await controller.Reading(reading, CancellationToken.None));
        var request = Assert.Single(stub.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(url, request.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        var json = JsonSerializer.Serialize(result.Value);
        Assert.Contains("\"readOnly\":true", json);
        Assert.Contains("\"delivery\":\"NOT_SENT\"", json);
        Assert.Contains("\"queued\":2", json);
        Assert.DoesNotContain(Token, json);
    }

    [Fact]
    public async Task Mission_receipt_requires_a_lowercase_uuid_and_maps_upstream_not_found()
    {
        var (controller, _, stub) = Build("staff", Token, _ => Json("""{"error":"MISSION_RECEIPT_NOT_FOUND"}""", HttpStatusCode.NotFound));
        Assert.Equal(404, Status(await controller.MissionReceipt(ReceiptId, CancellationToken.None)));
        Assert.Equal("https://factory.example.test/owner/mission-receipts/" + ReceiptId, Assert.Single(stub.Requests).RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("""[1,2,3]""")]
    [InlineData("""not json""")]
    [InlineData("""{"accessToken":"abc"}""")]
    [InlineData("""{"nested":{"clientSecret":"abc"}}""")]
    [InlineData("""{"items":[{"url":"https://cdn.example/x.png?X-Amz-Signature=abc"}]}""")]
    [InlineData("""{"header":"Bearer abc"}""")]
    public async Task Invalid_or_credential_shaped_upstream_payloads_fail_closed(string body)
    {
        var (controller, _, _) = Build("staff", Token, _ => Json(body));
        Assert.Equal(503, Status(await controller.Reading("productivity", CancellationToken.None)));
    }

    [Fact]
    public async Task Oversized_or_failing_upstream_fails_closed()
    {
        var big = "{\"x\":\"" + new string('a', FactoryConsoleReader.MaximumBytes) + "\"}";
        Assert.Equal(503, Status(await Build("staff", Token, _ => Json(big)).Controller.Reading("productivity", CancellationToken.None)));
        Assert.Equal(503, Status(await Build("staff", Token, _ => Json("{}", HttpStatusCode.InternalServerError)).Controller.Reading("productivity", CancellationToken.None)));
        Assert.Equal(503, Status(await Build("staff", Token, _ => throw new HttpRequestException("down")).Controller.Reading("productivity", CancellationToken.None)));
    }

    // #575 8114144213: a transient Factory 503 (parallel readings contending for the monitor connection) is retried once.
    [Fact]
    public async Task One_transient_upstream_failure_is_retried_once_and_then_served()
    {
        var calls = 0;
        var (controller, _, stub) = Build("staff", Token, _ => ++calls == 1
            ? Json("""{"error":"OWNER_MISSIONS_PREVIEW_UNAVAILABLE"}""", HttpStatusCode.ServiceUnavailable)
            : Json("""{"schema":"alpha.captain-mission-plan-preview/v1","totals":{"plans":1}}"""));
        var result = Assert.IsType<OkObjectResult>(await controller.Reading("missions-preview", CancellationToken.None));
        Assert.Equal(2, stub.Requests.Count);
        Assert.All(stub.Requests, r => Assert.Equal("https://factory.example.test/owner/missions/preview", r.RequestUri!.AbsoluteUri));
        Assert.Contains("\"plans\":1", JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public async Task A_persistent_failure_is_tried_at_most_twice_and_refusals_are_never_retried()
    {
        var down = Build("staff", Token, _ => Json("{}", HttpStatusCode.ServiceUnavailable));
        Assert.Equal(503, Status(await down.Controller.Reading("productivity", CancellationToken.None)));
        Assert.Equal(2, down.Stub.Requests.Count);
        var unreachable = Build("staff", Token, _ => throw new HttpRequestException("down"));
        Assert.Equal(503, Status(await unreachable.Controller.Reading("productivity", CancellationToken.None)));
        Assert.Equal(2, unreachable.Stub.Requests.Count);
        foreach (var answer in new Func<HttpResponseMessage>[] {
            () => Json("""{"accessToken":"abc"}"""), () => Json("{}", HttpStatusCode.InternalServerError),
            () => Json("{}", HttpStatusCode.Unauthorized), () => Json("{}", HttpStatusCode.NotFound) })
        {
            var built = Build("staff", Token, _ => answer());
            await built.Controller.Reading("productivity", CancellationToken.None);
            Assert.Single(built.Stub.Requests);
        }
    }

    [Fact]
    public async Task The_source_label_never_claims_staging_from_the_host()
    {
        var json = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await Build("staff", Token).Controller.Reading("productivity", CancellationToken.None)).Value);
        Assert.DoesNotContain("STAGING", json);
        Assert.Matches("\"factorySource\":\"(CONFIGURED|DEFAULT_ORIGIN)\"", json);
    }

    // #575 8114144213: a refused Factory reading reports its fixed reason code instead of a bare "unavailable".
    [Theory]
    [InlineData("""{"error":"OWNER_MISSIONS_DISABLED"}""", "OWNER_MISSIONS_DISABLED")]
    [InlineData("""{"error":"OWNER_MISSIONS_PREVIEW_UNAVAILABLE"}""", "OWNER_MISSIONS_PREVIEW_UNAVAILABLE")]
    [InlineData("""{"error":"OWNER_AUTH_REQUIRED"}""", "OWNER_AUTH_REQUIRED")]
    [InlineData("""{"error":"postgres://user:secret@host/db"}""", "FACTORY_READING_UNAVAILABLE")]
    [InlineData("""{"error":"SOME_OTHER_CODE"}""", "FACTORY_READING_UNAVAILABLE")]
    [InlineData("""{"message":"OWNER_MISSIONS_DISABLED"}""", "FACTORY_READING_UNAVAILABLE")]
    [InlineData("""not json""", "FACTORY_READING_UNAVAILABLE")]
    public async Task Refused_upstream_passes_through_only_allowlisted_reason_codes(string body, string expected)
    {
        var (controller, _, _) = Build("staff", Token, _ => Json(body, HttpStatusCode.ServiceUnavailable));
        var result = Assert.IsType<ObjectResult>(await controller.Reading("missions-preview", CancellationToken.None));
        Assert.Equal(503, result.StatusCode);
        Assert.Contains(expected, System.Text.Json.JsonSerializer.Serialize(result.Value));
        Assert.Equal(expected == "FACTORY_READING_UNAVAILABLE" ? null : expected, FactoryConsoleReader.FactoryReason(Encoding.UTF8.GetBytes(body)));
    }

    // Review 8115421911: a refusal body without Content-Length (chunked) is read only up to the limit, never buffered whole.
    private sealed class EndlessStream : Stream
    {
        public long BytesRead;
        public override int Read(byte[] buffer, int offset, int count) { Array.Fill(buffer, (byte)'a', offset, count); BytesRead += count; return count; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Unknown_length_refusal_body_is_read_only_up_to_the_limit()
    {
        var streams = new List<EndlessStream>();
        var (controller, _, stub) = Build("staff", Token, _ =>
        {
            var stream = new EndlessStream(); streams.Add(stream);
            var content = new StreamContent(stream);
            Assert.Null(content.Headers.ContentLength);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = content };
        });
        var result = Assert.IsType<ObjectResult>(await controller.Reading("missions-preview", CancellationToken.None));
        Assert.Equal(503, result.StatusCode);
        Assert.Contains("FACTORY_READING_UNAVAILABLE", JsonSerializer.Serialize(result.Value));
        Assert.Equal(2, stub.Requests.Count); // transient without a known reason: one retry
        Assert.All(streams, s => Assert.True(s.BytesRead <= 64 * 1024, $"read {s.BytesRead} bytes"));
    }

    [Theory]
    [InlineData("OWNER_MISSIONS_DISABLED")]
    [InlineData("OWNER_AUTH_REQUIRED")]
    [InlineData("OWNER_SCOPE_REQUIRED")]
    public async Task Deterministic_refusal_codes_are_not_retried_even_as_503(string code)
    {
        var (controller, _, stub) = Build("staff", Token, _ => Json($$"""{"error":"{{code}}"}""", HttpStatusCode.ServiceUnavailable));
        var result = Assert.IsType<ObjectResult>(await controller.Reading("missions-preview", CancellationToken.None));
        Assert.Contains(code, JsonSerializer.Serialize(result.Value));
        Assert.Single(stub.Requests);
    }

    [Fact]
    public void Oversized_refusal_body_is_ignored()
    {
        var body = "{\"error\":\"OWNER_MISSIONS_DISABLED\",\"pad\":\"" + new string('a', 1100) + "\"}";
        Assert.Null(FactoryConsoleReader.FactoryReason(Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public void Ordinary_count_fields_are_not_mistaken_for_credentials()
    {
        var result = FactoryConsoleReader.Validate(Encoding.UTF8.GetBytes("""{"tokensUsed":12,"sessionCount":3,"costUsd":0,"summary":{"verified":1}}"""));
        Assert.Equal(200, result.Status);
    }
}
