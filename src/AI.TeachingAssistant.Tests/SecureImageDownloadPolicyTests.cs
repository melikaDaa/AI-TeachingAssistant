using System.Net;
using AI.TeachingAssistant.Infrastructure.Ai;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class SecureImageDownloadPolicyTests
{
    [Theory]
    [InlineData("https://images.vendor.invalid/a.png", "https://images.vendor.invalid", true)]
    [InlineData("http://images.vendor.invalid/a.png", "https://images.vendor.invalid", false)]
    [InlineData("https://images.vendor.invalid.evil.test/a.png", "https://images.vendor.invalid", false)]
    [InlineData("https://user@images.vendor.invalid/a.png", "https://images.vendor.invalid", false)]
    [InlineData("https://127.0.0.1/a.png", "https://127.0.0.1", false)]
    [InlineData("https://images.vendor.invalid/a.png", "", false)]
    public void Origin_policy_is_exact_and_fail_closed(string url, string origin, bool expected) =>
        Assert.Equal(expected, SecureImageDownloadPolicy.IsAllowed(new Uri(url), origin));

    [Fact]
    public void Handler_disables_proxy_and_redirects()
    {
        var policy = new SecureImageDownloadPolicy(new FakeResolver(IPAddress.Parse("8.8.8.8")), new FakeConnector());
        using var handler = SecureImageDownloadPolicy.CreateHandler(policy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("10.1.2.3", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("240.0.0.1", false)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2001:2::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    public void Classifies_global_and_special_addresses(string address, bool expected) =>
        Assert.Equal(expected, SecureImageDownloadPolicy.IsGlobalUnicast(IPAddress.Parse(address)));

    [Fact]
    public async Task Pins_socket_to_validated_dns_answer()
    {
        var chosen = IPAddress.Parse("8.8.8.8");
        var connector = new FakeConnector();
        var policy = new SecureImageDownloadPolicy(new FakeResolver(chosen), connector);
        await policy.ConnectAsync("cdn.vendor.invalid", 443, CancellationToken.None);
        Assert.Equal(chosen, connector.Address);
    }

    [Fact]
    public async Task Rejects_rebinding_to_disallowed_answer_before_connecting()
    {
        var resolver = new SequenceResolver(IPAddress.Parse("8.8.8.8"), IPAddress.Parse("169.254.169.254"));
        var connector = new FakeConnector();
        var policy = new SecureImageDownloadPolicy(resolver, connector);
        await policy.ConnectAsync("cdn.vendor.invalid", 443, CancellationToken.None);
        await Assert.ThrowsAsync<HttpRequestException>(() => policy.ConnectAsync("cdn.vendor.invalid", 443, CancellationToken.None).AsTask());
        Assert.Equal(1, connector.Calls);
    }

    private sealed class FakeResolver(params IPAddress[] addresses) : IImageDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Task.FromResult(addresses);
    }

    private sealed class SequenceResolver(params IPAddress[] answers) : IImageDnsResolver
    {
        private int _index;
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult(new[] { answers[Math.Min(Interlocked.Increment(ref _index) - 1, answers.Length - 1)] });
    }

    private sealed class FakeConnector : IImageSocketConnector
    {
        public IPAddress? Address { get; private set; }
        public int Calls { get; private set; }
        public ValueTask<Stream> ConnectAsync(IPAddress address, int port, CancellationToken cancellationToken)
        {
            Address = address;
            Calls++;
            return ValueTask.FromResult<Stream>(new MemoryStream());
        }
    }
}
