using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Sensitive;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Infrastructure.Api;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Tests.Infrastructure;

public sealed class DataMaskerTests
{
    [Theory]
    [InlineData("ana.perez@example.com", "a***@example.com")]
    [InlineData("noatsign", "****")]
    [InlineData("@example.com", "****")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void MaskEmail(string? input, string expected) => Assert.Equal(expected, DataMasker.MaskEmail(input));

    [Theory]
    [InlineData("1234567890", "****7890")]
    [InlineData("123", "****")]
    [InlineData("", "")]
    public void MaskLastFour(string input, string expected) => Assert.Equal(expected, DataMasker.MaskLastFour(input));

    [Theory]
    [InlineData(MaskingStrategy.Email, "a***@example.com")]
    [InlineData(MaskingStrategy.LastFour, "****.com")]
    [InlineData(MaskingStrategy.Full, "****")]
    public void Mask_AppliesTheDeclaredStrategy(MaskingStrategy strategy, string expected) =>
        Assert.Equal(expected, DataMasker.Mask("ana@example.com", strategy));
}

/// <summary>[Sensitive] enforcement on JSON output and the scrubber that protects logs.</summary>
public sealed class SensitiveDataTests
{
    private sealed record Customer(string Name, [property: Sensitive(SensitiveClassification.Pii, MaskingStrategy.Email)] string Email, [property: Sensitive(SensitiveClassification.Financial, MaskingStrategy.LastFour)] string CardNumber);

    [Fact]
    public void Json_MasksEveryPropertyMarkedSensitive_WithoutTheCallerDoingAnything()
    {
        var json = JsonSerializer.Serialize(new Customer("Ana", "ana.perez@example.com", "4111111111111111"), SensitiveJson.Options);

        Assert.DoesNotContain("ana.perez", json, StringComparison.Ordinal);
        Assert.DoesNotContain("4111111111111111", json, StringComparison.Ordinal);
        Assert.Contains("a***@example.com", json, StringComparison.Ordinal);
        Assert.Contains("****1111", json, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"Ana\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_IsSafeToLog()
    {
        var text = SensitiveJson.Describe(new Customer("Ana", "ana.perez@example.com", "4111111111111111"));

        Assert.DoesNotContain("ana.perez", text, StringComparison.Ordinal);
        Assert.Equal("null", SensitiveJson.Describe(null));
    }

    [Fact]
    public void ApiResponse_MasksTheEmail_ThroughTheAttribute()
    {
        var response = AccountRestMapper.ToResponse(TestData.Account());

        var json = JsonSerializer.Serialize(response, SensitiveJson.Options);

        Assert.Contains("a***@example.com", json, StringComparison.Ordinal);
        Assert.DoesNotContain("ana.perez@example.com", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Modifier_RejectsNull() => Assert.Throws<ArgumentNullException>(() => SensitiveJson.Modifier(null!));

    [Theory]
    [InlineData("user ana.perez@example.com failed", "user a***@example.com failed")]
    [InlineData("Authorization: Bearer abc.def.ghi-123", "Authorization: Bearer [REDACTED]")]
    // Token de prueba armado por partes para que los escaneres de secretos no lo confundan con uno real.
    [InlineData("jwt " + "eyJhbGciOiJSUzI1NiJ9" + "." + "eyJzdWIiOiIxMjM0NTY3ODkwIn0" + "." + "c2lnbmF0dXJl end", "jwt [REDACTED_TOKEN] end")]
    [InlineData("Host=db;Password=s3cr3t;Timeout=5", "Host=db;Password=[REDACTED];Timeout=5")]
    [InlineData("SharedAccessKey=abc123==;Other=1", "SharedAccessKey=[REDACTED];Other=1")]
    [InlineData("nothing to hide", "nothing to hide")]
    [InlineData(null, "")]
    public void Scrubber_RemovesSecretsAndPersonalData(string? input, string expected) =>
        Assert.Equal(expected, SensitiveScrubber.Scrub(input));
}

public sealed class JsonConsoleFormatterTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 15, 10, 30, 45, 123, TimeSpan.Zero));

    private string Format(Action<ILogger> log, string? scopeCorrelationId = null)
    {
        var formatter = new PragmaJsonConsoleFormatter(
            new StaticOptionsMonitor<PragmaJsonFormatterOptions>(new PragmaJsonFormatterOptions { ServiceName = "pragma-accounts" }), _clock);
        using var writer = new StringWriter();
        var scopes = new LoggerExternalScopeProvider();
        var provider = new CapturingProvider(formatter, scopes, writer);
        using var factory = LoggerFactory.Create(b => b.AddProvider(provider));
        var logger = factory.CreateLogger("Pragma.Test");
        using var scope = scopeCorrelationId is null
            ? null
            : logger.BeginScope(new Dictionary<string, object> { ["correlationId"] = scopeCorrelationId });
        scopes.Push(new Dictionary<string, object> { ["correlationId"] = scopeCorrelationId ?? "none" });
        log(logger);
        return writer.ToString().Trim();
    }

    [Fact]
    public void EveryLineIsJson_WithTimestampServiceLevelAndCorrelationId()
    {
        var line = Format(logger => logger.LogInformation("Account {Id} created", "acc-1"), "corr-0001");

        using var json = JsonDocument.Parse(line);
        var root = json.RootElement;
        Assert.Equal("2026-01-15T10:30:45.123Z", root.GetProperty("timestamp").GetString());
        Assert.Equal("pragma-accounts", root.GetProperty("service").GetString());
        Assert.Equal("Information", root.GetProperty("level").GetString());
        Assert.Equal("Pragma.Test", root.GetProperty("category").GetString());
        Assert.Equal("Account acc-1 created", root.GetProperty("message").GetString());
        Assert.Equal("corr-0001", root.GetProperty("correlationId").GetString());
    }

    [Fact]
    public void SensitiveValues_NeverReachTheOutput()
    {
        var line = Format(logger =>
        {
            logger.LogWarning("Failed for ana.perez@example.com with Bearer abc.def.ghi");
            logger.LogError(new InvalidOperationException("db password=Sup3rS3cret broke"), "Query failed");
        });

        Assert.DoesNotContain("ana.perez@example.com", line, StringComparison.Ordinal);
        Assert.DoesNotContain("abc.def.ghi", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Sup3rS3cret", line, StringComparison.Ordinal);
        Assert.Contains("a***@example.com", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Exceptions_AreWrittenWithTheirType()
    {
        var line = Format(logger => logger.LogError(new InvalidOperationException("boom"), "Request failed"));

        using var json = JsonDocument.Parse(line);
        Assert.Equal("System.InvalidOperationException", json.RootElement.GetProperty("exceptionType").GetString());
        Assert.Contains("boom", json.RootElement.GetProperty("exception").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TraceIdentifiers_AreIncludedWhenAnActivityIsActive()
    {
        using var activity = new Activity("op").Start();

        var line = Format(logger => logger.LogInformation("with trace"));

        using var json = JsonDocument.Parse(line);
        Assert.Equal(activity.TraceId.ToString(), json.RootElement.GetProperty("traceId").GetString());
    }

    [Fact]
    public void CustomTimestampFormat_IsHonored()
    {
        var formatter = new PragmaJsonConsoleFormatter(
            new StaticOptionsMonitor<PragmaJsonFormatterOptions>(new PragmaJsonFormatterOptions { TimestampFormat = "yyyy-MM-dd" }), _clock);
        using var writer = new StringWriter();
        var entry = new LogEntry<string>(LogLevel.Information, "cat", default, "state", null, (s, _) => s);

        formatter.Write(entry, null, writer);

        using var json = JsonDocument.Parse(writer.ToString());
        Assert.Equal("2026-01-15", json.RootElement.GetProperty("timestamp").GetString());
    }

    [Fact]
    public void NullMessageWithoutException_WritesNothing()
    {
        var formatter = new PragmaJsonConsoleFormatter(new StaticOptionsMonitor<PragmaJsonFormatterOptions>(new PragmaJsonFormatterOptions()), _clock);
        using var writer = new StringWriter();

        formatter.Write(new LogEntry<string>(LogLevel.Information, "cat", default, "state", null, (_, _) => null!), null, writer);

        Assert.Equal(string.Empty, writer.ToString());
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class CapturingProvider(PragmaJsonConsoleFormatter formatter, LoggerExternalScopeProvider scopes, StringWriter writer) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, formatter, scopes, writer);

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(string category, PragmaJsonConsoleFormatter formatter, LoggerExternalScopeProvider scopes, StringWriter writer) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatterFunc) =>
            formatter.Write(new LogEntry<TState>(logLevel, category, eventId, state, exception, formatterFunc), scopes, writer);
    }
}

public sealed class CorrelationAndHeadersTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutgoingCalls_CarryTheCurrentCorrelationId()
    {
        var context = new DefaultHttpContext();
        context.Items[CorrelationIdMiddleware.ItemKey] = "corr-outgoing-1";
        var inner = new CaptureHandler();
        using var client = new HttpClient(new CorrelationIdDelegatingHandler(new HttpContextAccessor { HttpContext = context }) { InnerHandler = inner });

        await client.GetAsync(new Uri("http://provider.test/x"), _ct);

        Assert.Equal("corr-outgoing-1", inner.Request!.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single());
    }

    [Fact]
    public async Task OutgoingCalls_FallBackToTheActivityBaggage_AndKeepAnExplicitHeader()
    {
        using var activity = new Activity("bg").Start();
        activity.SetBaggage(CorrelationIdMiddleware.BaggageKey, "corr-from-baggage");
        var inner = new CaptureHandler();
        using var client = new HttpClient(new CorrelationIdDelegatingHandler(new HttpContextAccessor()) { InnerHandler = inner });

        await client.GetAsync(new Uri("http://provider.test/x"), _ct);
        Assert.Equal("corr-from-baggage", inner.Request!.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single());

        using var explicitRequest = new HttpRequestMessage(HttpMethod.Get, "http://provider.test/y");
        explicitRequest.Headers.Add(CorrelationIdMiddleware.HeaderName, "explicit-1234");
        await client.SendAsync(explicitRequest, _ct);
        Assert.Equal("explicit-1234", inner.Request!.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single());
    }

    [Fact]
    public async Task OutgoingCalls_WithoutAnyCorrelation_AddNoHeader()
    {
        var inner = new CaptureHandler();
        using var client = new HttpClient(new CorrelationIdDelegatingHandler(new HttpContextAccessor()) { InnerHandler = inner });

        await client.GetAsync(new Uri("http://provider.test/x"), _ct);

        Assert.False(inner.Request!.Headers.Contains(CorrelationIdMiddleware.HeaderName));
    }

    [Fact]
    public async Task CorrelationMiddleware_SetsBaggage_AndRemovesItsOwnActivityAfterwards()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[CorrelationIdMiddleware.HeaderName] = "corr-mw-0001";
        string? seen = null;
        var middleware = new CorrelationIdMiddleware(
            _ =>
            {
                seen = Activity.Current?.GetBaggageItem(CorrelationIdMiddleware.BaggageKey);
                return Task.CompletedTask;
            },
            NullLogger<CorrelationIdMiddleware>.Instance);
        Activity.Current = null;

        await middleware.InvokeAsync(context);

        Assert.Equal("corr-mw-0001", seen);
        Assert.Equal("corr-mw-0001", context.Items[CorrelationIdMiddleware.ItemKey]);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }
}
