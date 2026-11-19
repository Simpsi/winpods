using System.Text;

namespace WinPods.Core.Tests.Fakes;

internal static class Hex
{
    /// <summary>Parses "07 19 01 ..." (spaces optional) into bytes.</summary>
    public static byte[] Bytes(string hex) => Convert.FromHexString(hex.Replace(" ", string.Empty));

    /// <summary>Concatenates a hex prefix with NUL-terminated UTF-8 strings.</summary>
    public static byte[] WithStrings(string hexPrefix, params string[] strings)
    {
        var bytes = new List<byte>(Bytes(hexPrefix));
        foreach (var s in strings)
        {
            bytes.AddRange(Encoding.UTF8.GetBytes(s));
            bytes.Add(0x00);
        }
        return bytes.ToArray();
    }
}
