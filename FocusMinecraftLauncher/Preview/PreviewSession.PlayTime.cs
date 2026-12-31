using System.Diagnostics;
using System.Text.Json.Nodes;
using FocusMinecraftLauncher.Infrastructure.Configuration;
using FocusMinecraftLauncher.Infrastructure.Runtime;

namespace FocusMinecraftLauncher.Preview;

internal sealed record PlayedGame(PreviewInstance Instance, DateTimeOffset? LastStart, TimeSpan? PlayTime, TimeSpan? Today = null);

public sealed partial class PreviewSession
{
    private const string PlayTimeKey = "playSeconds";
    private const string DailyPlayTimeKey = "dailyPlaySeconds";

    private static TimeSpan? DailyTime(JsonNode? entry, DateTime day) =>
        entry is JsonObject record && record["day"] is JsonValue stored &&
        stored.TryGetValue<string>(out var value) && value == day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            ? ReadPlayTime(record["seconds"]) : null;

    // 同一轮刷新只取一次配置快照。旧版有启动耗时记录但没有游戏时长，两者不能相互替代。
    internal IEnumerable<PlayedGame> GetPlayHistory()
    {
        var config = _configuration.ReadSections(LaunchTimingKey, PlayTimeKey, DailyPlayTimeKey);
        var timings = config[LaunchTimingKey] as JsonObject;
        var durations = config[PlayTimeKey] as JsonObject;
        var daily = config[DailyPlayTimeKey] as JsonObject;
        var today = DateTime.Today;
        foreach (var game in DisplayInstances)
        {
            var key = InstanceStore.Key(game.Root, game.Id);
            DateTimeOffset? last = null;
            if (timings?[key] is JsonArray { Count: > 0 } samples && samples[0] is JsonObject sample &&
                sample[nameof(LaunchTimingSample.StartedAt)] is JsonValue date &&
                date.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, out var time))
                last = time.ToLocalTime();
            yield return new PlayedGame(game, last, ReadPlayTime(durations?[key]), DailyTime(daily?[key], today));
        }
    }

    private static TimeSpan? ReadPlayTime(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<double>(out var seconds) && seconds is >= 0 and < 1e11
            ? TimeSpan.FromSeconds(seconds) : null;

    private void NotifyPlayTimeChanged() => LaunchTimingsChanged?.Invoke();

    // 只统计当前启动器实际观察到的进程生命周期，退出时一次性写入。取消路径未必有 GameExited。
    private sealed class PlaySession(PreviewSession session, PreviewInstance instance) : IDisposable
    {
        private readonly Stopwatch _elapsed = new();
        public void Start() => _elapsed.Start();
        private DateTimeOffset _ended;
        public void Stop()
        {
            if (!_elapsed.IsRunning) return;
            _elapsed.Stop();
            _ended = DateTimeOffset.Now;
        }

        public void Dispose()
        {
            Stop();
            if (_elapsed.ElapsedTicks == 0) return;
            var key = InstanceStore.Key(instance.Root, instance.Id);
            session._configuration.ChangeLauncher(document =>
            {
                var durations = LauncherConfiguration.Object(document, PlayTimeKey);
                durations[key] = (ReadPlayTime(durations[key]) ?? TimeSpan.Zero).TotalSeconds + _elapsed.Elapsed.TotalSeconds;

                // 每个实例只保留最近一个活动日。跨午夜时仅累计本地零点之后的部分。
                var daily = LauncherConfiguration.Object(document, DailyPlayTimeKey);
                var day = _ended.LocalDateTime.Date;
                double seconds = Math.Min(_elapsed.Elapsed.TotalSeconds, (_ended - new DateTimeOffset(day)).TotalSeconds);
                daily[key] = new JsonObject
                {
                    ["day"] = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    ["seconds"] = (DailyTime(daily[key], day) ?? TimeSpan.Zero).TotalSeconds + seconds
                };
            });
            session.NotifyPlayTimeChanged();
        }
    }
}
