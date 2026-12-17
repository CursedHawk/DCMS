using System.Net;
using Dcms.AdminApi.Sites.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Dcms.IntegrationTests.Sites;

/// <summary>Forgejo now and then answers 404 for a repository it has (CI, 2026-12-17): the pull list asks once more.</summary>
public sealed class ForgejoPullListTests
{
    private sealed class Answers(params HttpStatusCode[] codes) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(codes[Math.Min(Calls++, codes.Length - 1)]) { Content = new StringContent("[]") });
    }

    private static ForgejoClient Client(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://forgejo.invalid/") }, Options.Create(new ForgejoOptions()), NullLogger<ForgejoClient>.Instance);

    [Fact]
    public async Task One_404_is_asked_again()
    {
        var answers = new Answers(HttpStatusCode.NotFound, HttpStatusCode.OK);
        (await Client(answers).ListOpenPullsAsync("tenant-a", "main", TestContext.Current.CancellationToken)).Should().BeEmpty();
        answers.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_repository_that_stays_missing_still_fails()
    {
        var answers = new Answers(HttpStatusCode.NotFound);
        await FluentActions.Awaiting(() => Client(answers).ListOpenPullsAsync("tenant-a", "gone", TestContext.Current.CancellationToken))
            .Should().ThrowAsync<HttpRequestException>();
        answers.Calls.Should().Be(2);
    }
}
