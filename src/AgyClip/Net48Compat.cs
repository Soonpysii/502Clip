using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AgyClip;

/// <summary>
/// Minimal zero-dependency compatibility helpers enabling the entire C# 12 codebase
/// to run directly on Windows 10 / Windows 11 built-in .NET Framework 4.8.
/// </summary>
internal static class Net48Compat
{
    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    public static int CurrentProcessId { get; } = Process.GetCurrentProcess().Id;

    public static string? CurrentProcessPath { get; } = Process.GetCurrentProcess().MainModule?.FileName;

    public static long TickCount64 => (long)GetTickCount64();

    public static int Clamp(int value, int min, int max) =>
        value < min ? min : (value > max ? max : value);

    public static double Clamp(double value, double min, double max) =>
        value < min ? min : (value > max ? max : value);

    public static float Clamp(float value, float min, float max) =>
        value < min ? min : (value > max ? max : value);

    public static string ToHexString(byte[] bytes)
    {
        if (bytes.Length == 0) return string.Empty;
        var chars = new char[bytes.Length * 2];
        const string hex = "0123456789ABCDEF";
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            chars[i * 2] = hex[b >> 4];
            chars[i * 2 + 1] = hex[b & 0x0F];
        }
        return new string(chars);
    }

    public static byte[] Sha256Hash(byte[] data)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(data);
    }

    public static void WriteInt32LE(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    public static void WriteUInt16LE(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
    }

    public static bool Contains(this string source, char value) =>
        source.IndexOf(value) >= 0;

    public static bool Contains(this string source, string value, StringComparison comparison) =>
        source.IndexOf(value, comparison) >= 0;

    public static bool EndsWith(this string source, char value) =>
        source.Length > 0 && source[source.Length - 1] == value;

    public static bool StartsWith(this string source, char value) =>
        source.Length > 0 && source[0] == value;

    public static bool Remove<TKey, TValue>(this Dictionary<TKey, TValue> dict, TKey key, out TValue value)
        where TKey : notnull
    {
        if (dict.TryGetValue(key, out value!))
        {
            dict.Remove(key);
            return true;
        }
        value = default!;
        return false;
    }

    public static void Deconstruct<TKey, TValue>(this KeyValuePair<TKey, TValue> kvp, out TKey key, out TValue value)
    {
        key = kvp.Key;
        value = kvp.Value;
    }
}
