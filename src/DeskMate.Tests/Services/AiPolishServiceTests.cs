using System.Net;
using System.Net.Http;
using System.Text;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using DeskMate.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeskMate.Tests.Services;

public sealed class AiPolishServiceTests
{
    private sealed class StubConfigService : IConfigService
    {
        public AppConfig Current { get; } = new();
        public string FilePath => "memory";
        public event EventHandler? ConfigChanged;
        public Task LoadAsync() => Task.CompletedTask;
        public Task ResetAsync() => Task.CompletedTask;
        public Task SaveAsync()
        {
            ConfigChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(_handler(request));
        }
    }

    [Fact]
    public void IsConfigured_RequiresApiKeyForRemoteEndpoints_AllowsEmptyKeyForLocalhost()
    {
        var config = new StubConfigService();
        config.Current.AiApiBaseUrl = "https://api.deepseek.com/v1";
        config.Current.AiModel = "deepseek-chat";
        config.Current.AiApiKey = "";

        var service = new AiPolishService(config, NullLogger<AiPolishService>.Instance);
        Assert.False(service.IsConfigured);

        config.Current.AiApiKey = "sk-test";
        Assert.True(service.IsConfigured);

        config.Current.AiApiBaseUrl = "http://localhost:11434/v1";
        config.Current.AiApiKey = "";
        Assert.True(service.IsConfigured);
    }

    [Fact]
    public async Task PolishAsync_ReturnsPolishedText_WhenApiSucceeds()
    {
        var config = new StubConfigService();
        config.Current.AiApiBaseUrl = "https://api.example.com/v1";
        config.Current.AiApiKey = "sk-demo";
        config.Current.AiModel = "demo-model";

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"role":"assistant","content":"  润色后的清晰正文  "}}]}""",
                Encoding.UTF8,
                "application/json"),
        });

        using var http = new HttpClient(handler);
        var service = new AiPolishService(config, NullLogger<AiPolishService>.Instance, http);

        var result = await service.PolishAsync("原始杂乱的便签内容", AiPolishMode.Polish);

        Assert.True(result.Success);
        Assert.Equal("润色后的清晰正文", result.Text);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal("https://api.example.com/v1/chat/completions", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization?.Scheme);
        Assert.Equal("sk-demo", handler.LastRequest.Headers.Authorization?.Parameter);
    }

    [Fact]
    public async Task PolishAsync_ExtractsErrorMessage_WhenApiReturnsFailure()
    {
        var config = new StubConfigService();
        config.Current.AiApiBaseUrl = "https://api.example.com/v1/chat/completions";
        config.Current.AiApiKey = "sk-bad";
        config.Current.AiModel = "demo-model";

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                """{"error":{"message":"Invalid API key"}}""",
                Encoding.UTF8,
                "application/json"),
        });

        using var http = new HttpClient(handler);
        var service = new AiPolishService(config, NullLogger<AiPolishService>.Instance, http);

        var result = await service.PolishAsync("需要润色的内容", AiPolishMode.TodoList);

        Assert.False(result.Success);
        Assert.Contains("Invalid API key", result.ErrorMessage);
        Assert.Equal("https://api.example.com/v1/chat/completions", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task PolishAsync_ReturnsFailure_WhenTextIsEmpty()
    {
        var config = new StubConfigService();
        config.Current.AiApiKey = "sk-demo";

        var service = new AiPolishService(config, NullLogger<AiPolishService>.Instance);
        var result = await service.PolishAsync("   ");

        Assert.False(result.Success);
        Assert.NotNull(result.ErrorMessage);
    }
}
