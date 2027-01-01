namespace FocusMinecraftLauncher.Infrastructure.Content;

/// <summary>随当前构建发布的“开发者的话”。已读记录自动使用启动器的完整版本号。</summary>
internal sealed record DeveloperMessage(bool Enabled, string Text)
{
    // 发布前只需编辑开关和正文。新版本没有留言时将 Enabled 设为 false，多段正文用 \n\n 分隔。
    internal static DeveloperMessage Current { get; } = new(
        Enabled: true,
        Text: "2027年，新年快乐！");
}
