using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mars.UI.Services;

// Owned by the connection view model; subscriptions and callbacks run on the UI thread.
public class HttpPollingService : IDisposable
{
    private sealed class EndpointSubscription(int intervalMs)
    {
        public int IntervalMs { get; set; } = intervalMs;
        public List<(Func<bool> IsActive, Action<string, JsonElement?> Callback)> Callbacks { get; } = new();
        public (string Raw, JsonElement? Json)? LastPayload { get; set; }
    }

    private readonly IMarsApiClient _apiClient;
    private readonly string _ip;
    private readonly string _port;
    private readonly string _token;
    private readonly Action? _onConnectionLost;
    private readonly Dictionary<string, EndpointSubscription> _subscriptions = new();
    private readonly CancellationTokenSource _lifetime = new();
    private int _consecutiveFailures;
    private const int MaxConsecutiveFailures = 8;

    public HttpPollingService(IMarsApiClient apiClient, string ip, string port, string token, Action? onConnectionLost = null)
    {
        _apiClient = apiClient;
        _ip = ip;
        _port = port;
        _token = token;
        _onConnectionLost = onConnectionLost;
        LifetimeToken = _lifetime.Token;
    }

    internal CancellationToken LifetimeToken { get; }

    public void Subscribe(string endpoint, int intervalMs, Func<bool> isActive, Action<string, JsonElement?> onData)
    {
        if (LifetimeToken.IsCancellationRequested || string.IsNullOrEmpty(endpoint) || intervalMs <= 0)
            return;

        if (_subscriptions.TryGetValue(endpoint, out var entry))
        {
            entry.IntervalMs = Math.Min(entry.IntervalMs, intervalMs);
            entry.Callbacks.Add((isActive, onData));
            if (entry.LastPayload is { } payload && isActive())
                onData(payload.Raw, payload.Json);
            return;
        }

        entry = new EndpointSubscription(intervalMs);
        entry.Callbacks.Add((isActive, onData));
        _subscriptions.Add(endpoint, entry);
        _ = PollAsync(endpoint, entry, LifetimeToken);
    }

    internal static JsonElement? ParsePayload(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task PollAsync(string endpoint, EndpointSubscription entry, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (entry.Callbacks.Any(callback => callback.IsActive()))
                {
                    (string Raw, JsonElement? Json) payload;
                    try
                    {
                        var raw = await _apiClient.FetchTextAsync(_ip, _port, _token, endpoint, ct);
                        ct.ThrowIfCancellationRequested();
                        _consecutiveFailures = 0;
                        payload = (raw, ParsePayload(raw));
                        entry.LastPayload = payload;
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        if (++_consecutiveFailures == MaxConsecutiveFailures)
                            _onConnectionLost?.Invoke();
                        entry.LastPayload = null;
                        payload = (string.Empty, null);
                    }

                    foreach (var callback in entry.Callbacks.ToArray())
                    {
                        if (ct.IsCancellationRequested) break;
                        if (callback.IsActive()) callback.Callback(payload.Raw, payload.Json);
                    }
                }

                await Task.Delay(entry.IntervalMs, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (LifetimeToken.IsCancellationRequested) return;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _subscriptions.Clear();
    }
}
