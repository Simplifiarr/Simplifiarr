using System.Net;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicBrainzClientTests
{
    private sealed class NoUpdates : IUpdateService
    {
#pragma warning disable CS0067
        public event Action? Changed;
#pragma warning restore CS0067
        public string CurrentVersion => "0.0.0";
        public UpdateState State => throw new NotSupportedException();
        public InstallInfo Install => throw new NotSupportedException();
        public ReleaseInfo? Available => null;
        public bool IsChecking => false;
        public string? Progress => null;
        public string? LastResult => null;
        public void SavePreferences(bool checkAutomatically, bool installAutomatically, string installTime) { }
        public Task CheckAsync() => Task.CompletedTask;
        public Task<string?> InstallAsync() => Task.FromResult<string?>(null);
        public Task SetChannelAsync(string channel) => Task.CompletedTask;
        public bool OnNightly => false;
    }

    /// <summary>Always busy: 503, and counts what it was sent.</summary>
    private sealed class Busy : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    [TestMethod]
    public async Task After_it_turns_a_request_away_a_first_look_asks_nothing_more_for_a_while()
    {
        var busy = new Busy();
        var client = new MusicBrainzClient(new HttpClient(busy), new NoUpdates(), cacheFolder: null);

        var first = new MusicLookupAnswer();
        Assert.IsNull(await client.GetReleaseAsync(Guid.NewGuid().ToString(), first));
        Assert.IsTrue(first.Unanswered);
        Assert.AreEqual(1, busy.Requests, "No quick asking again: that only counts against the address too.");

        var second = new MusicLookupAnswer();
        Assert.IsNull(await client.GetReleaseAsync(Guid.NewGuid().ToString(), second));
        Assert.IsTrue(second.Unanswered, "Left for going back over later.");
        Assert.AreEqual(1, busy.Requests, "Nothing is sent while it rests.");
    }
}
