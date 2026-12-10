using System.Security.Cryptography;
using System.Text;

namespace SurfaceJukebox.Utilities;

internal static class HashUtility
{
    public static string Sha256Short(string value)
    {
        using SHA256 sha = SHA256.Create();
        byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
        StringBuilder builder = new(32);
        for (int i = 0; i < 16 && i < bytes.Length; i++)
        {
            builder.Append(bytes[i].ToString("x2"));
        }

        return builder.ToString();
    }
}
