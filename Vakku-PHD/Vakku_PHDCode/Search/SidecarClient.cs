using System.Net.Http;
using System.Text;
using System.Text.Json;
using Vakku_PHD.Vakku_PHDCode.Sidecar;

namespace Vakku_PHD.Vakku_PHDCode.Search;

/// <summary>Owns the one sidecar process and talks to it. Starts it on first use; once it fails it stays off for the rest of the session.</summary>
public static class SidecarClient
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static SidecarProcess? _process;
    private static Task<bool>? _starting;
    private static bool _failed;
    public static string? Hello { get; private set; }

    public static Task<bool> EnsureStarted() => _starting ??= StartAsync();

    private static async Task<bool> StartAsync()
    {
        try
        {
            _process = new SidecarProcess();
            string hello = await _process.StartAsync(TimeSpan.FromSeconds(15));
            Hello = hello;
            MainFile.Logger.Info($"sidecar up on port {_process.Port}: {hello}");
            return true;
        }
        catch (Exception e)
        {
            _failed = true;
            LastFight.Event($"sidecar failed to start: {e.Message}");
            MainFile.Logger.Error($"sidecar failed to start; the Earring plays like vanilla: {e.Message}");
            return false;
        }
    }

    public sealed record Reply(JsonElement Action, JsonElement Stats, List<string> Warnings, string Raw);

    /// <summary>One search. Throws on any failure (timeout, refusal, bad reply): the caller falls back to vanilla.</summary>
    public static async Task<Reply> Search(Dictionary<string, object?> state, ModSettings settings)
    {
        if (_failed || !await EnsureStarted()) throw new InvalidOperationException("sidecar unavailable");
        var body = new Dictionary<string, object?>
        {
            ["state"] = state,
            ["settings"] = settings.SearchSettings(),
            ["time_budget"] = settings.SearchSeconds,
            ["use_potions"] = settings.UsePotions,
        };
        using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        // A search may take several budgets: with potions allowed it runs twice when the first line looks bad, and the paired and order checks follow.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(settings.SearchSeconds * 3 + 10));
        string text;
        System.Net.Http.HttpResponseMessage response;
        try
        {
            response = await Http.PostAsync($"{_process!.BaseUrl}/search", content, cts.Token);
            text = await response.Content.ReadAsStringAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"the search took longer than {clock.Elapsed.TotalSeconds:0.0} s (budget {settings.SearchSeconds} s)");
        }
        using var _ = response;
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"sidecar refused ({(int)response.StatusCode}): {text}");
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var warnings = new List<string>();
        if (root.TryGetProperty("warnings", out var w))
            foreach (var item in w.EnumerateArray()) warnings.Add(item.GetString() ?? "");
        return new Reply(root.GetProperty("action").Clone(), root.TryGetProperty("stats", out var s) ? s.Clone() : default, warnings, text);
    }

    /// <summary>The cards to take on the pick screen that `action` (a play made from `state`) opened: [(id, upgraded)], or null when the sidecar has no answer.</summary>
    public static async Task<List<(string Id, bool Upgraded)>?> Choose(Dictionary<string, object?> state, JsonElement action, List<Dictionary<string, object?>> offered, ModSettings settings)
    {
        if (_failed || _process == null) return null;
        try
        {
            var body = new Dictionary<string, object?>
            {
                ["state"] = state,
                ["play"] = action,
                ["offered"] = offered,
                ["settings"] = settings.SearchSettings(),
                ["time_budget"] = Math.Max(1.0, settings.SearchSeconds / 2.0),
            };
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(settings.SearchSeconds * 2 + 10));
            using var response = await Http.PostAsync($"{_process.BaseUrl}/choose", content, cts.Token);
            string text = await response.Content.ReadAsStringAsync(cts.Token);
            if (!response.IsSuccessStatusCode) { MainFile.Logger.Warn($"choose refused ({(int)response.StatusCode}): {text}"); return null; }
            using var doc = JsonDocument.Parse(text);
            var picks = new List<(string, bool)>();
            foreach (var p in doc.RootElement.GetProperty("picks").EnumerateArray())
                picks.Add((p.GetProperty("id").GetString() ?? "", p.GetProperty("upgraded").GetBoolean()));
            return picks;
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"choose failed, taking the first options: {e.Message}");
            return null;
        }
    }

    /// <summary>The root moves of the search under way and their visits so far, or null when it cannot be read.</summary>
    public static async Task<JsonElement?> Progress()
    {
        if (_process == null || _failed) return null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            string text = await Http.GetStringAsync($"{_process.BaseUrl}/progress", cts.Token);
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.GetProperty("children").Clone();
        }
        catch { return null; }
    }

    public static async Task FightOver()
    {
        if (_process == null || _failed) return;
        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Http.PostAsync($"{_process.BaseUrl}/fight_over", content, cts.Token);
        }
        catch { /* the next fight starts a fresh tree anyway */ }
    }
}
