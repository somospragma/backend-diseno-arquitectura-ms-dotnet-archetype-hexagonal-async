using System.Net;
using PactNet;
using PactNet.Matchers;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Infrastructure.CreditScore;
using Pragma.Accounts.Tests.TestSupport;

namespace Pragma.Accounts.Tests.Pact;

/// <summary>
/// Consumer-driven contract of the credit score provider (PactNet). The test states what this service needs from
/// the provider; the generated pact file (docs/pacts) is what the provider team verifies in its own pipeline.
/// </summary>
public sealed class CreditScorePactTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static IPactV4 NewPact() =>
        PactNet.Pact.V4("pragma-accounts", "credit-score-provider", new PactConfig
        {
            PactDir = RepoPaths.Combine("docs", "pacts"),
        });

    [Fact]
    public async Task GetCreditScore_ForAnExistingAccount_ReturnsScoreAndRating()
    {
        var pact = NewPact().WithHttpInteractions();
        pact.UponReceiving("a request for the credit score of an existing account")
                .Given("the account acc-1 has a credit score")
                .WithRequest(HttpMethod.Get, "/api/v1/credit-scores/acc-1")
            .WillRespond()
                .WithStatus(HttpStatusCode.OK)
                .WithHeader("Content-Type", Match.Regex("application/json; charset=utf-8", "^application/json"))
                .WithJsonBody(new
                {
                    accountId = Match.Type("acc-1"),
                    score = Match.Integer(710),
                    rating = Match.Type("A"),
                });

        await pact.VerifyAsync(async context =>
        {
            using var http = new HttpClient { BaseAddress = context.MockServerUri };
            var score = await new HttpCreditScoreGateway(http).GetAsync("acc-1", _ct);

            Assert.Equal(new CreditScore("acc-1", 710, "A"), score);
        });
    }

    [Fact]
    public async Task GetCreditScore_ForAnUnknownAccount_IsReportedAsUnavailable()
    {
        var pact = NewPact().WithHttpInteractions();
        pact.UponReceiving("a request for the credit score of an unknown account")
                .Given("the account missing has no credit score")
                .WithRequest(HttpMethod.Get, "/api/v1/credit-scores/missing")
            .WillRespond()
                .WithStatus(HttpStatusCode.NotFound);

        await pact.VerifyAsync(async context =>
        {
            using var http = new HttpClient { BaseAddress = context.MockServerUri };
            var ex = await Assert.ThrowsAsync<TechnicalException>(() => new HttpCreditScoreGateway(http).GetAsync("missing", _ct));

            Assert.Equal(ErrorCatalog.CreditScoreUnavailable, ex.Error);
        });
    }
}
