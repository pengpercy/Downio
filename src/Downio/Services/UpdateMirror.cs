using System;
using System.IO;

namespace Downio.Services;

internal static class UpdateMirror
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Downio", "update-mirror.txt");

    public static string? Current { get; private set; } = Read();
    public static event Action? Changed;

    public static string? Normalize(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            || uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        return uri.AbsoluteUri.TrimEnd('/') + "/";
    }

    private static string? Read()
    {
        try { return File.Exists(FilePath) ? Normalize(File.ReadAllText(FilePath)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static void Save(string? value)
    {
        var prefix = Normalize(value);
        if (prefix == null && !string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("请输入 HTTPS 地址，不含凭据、查询参数或片段。");
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        if (prefix == null) File.Delete(FilePath);
        else File.WriteAllText(FilePath, prefix);
        Current = prefix;
        Changed?.Invoke();
    }
}
