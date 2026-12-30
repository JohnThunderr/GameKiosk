// Shared by KioskLock.exe (verify only) and KioskSign.exe (sign).
// Signed files are plain "Key=Value" text; the signature is RSA-2048 / SHA-256, base64.
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

public static class Signing
{
    private static RSACryptoServiceProvider NewRsa()
    {
        RSACryptoServiceProvider rsa;
        try { rsa = new RSACryptoServiceProvider(new CspParameters(24)); }   // PROV_RSA_AES: supports SHA-256
        catch { rsa = new RSACryptoServiceProvider(); }
        rsa.PersistKeyInCsp = false;
        return rsa;
    }

    public static void NewKeyPair(out string privateXml, out string publicXml)
    {
        using (RSACryptoServiceProvider rsa = NewRsa())
        {
            using (RSACryptoServiceProvider gen = new RSACryptoServiceProvider(2048))
            {
                gen.PersistKeyInCsp = false;
                rsa.FromXmlString(gen.ToXmlString(true));
            }
            privateXml = rsa.ToXmlString(true);
            publicXml = rsa.ToXmlString(false);
        }
    }

    public static string Sign(byte[] data, string privateXml)
    {
        using (RSACryptoServiceProvider rsa = NewRsa())
        using (SHA256 sha = SHA256.Create())
        {
            rsa.FromXmlString(privateXml);
            return Convert.ToBase64String(rsa.SignData(data, sha));
        }
    }

    public static bool Verify(byte[] data, string signatureBase64, string publicXml)
    {
        try
        {
            byte[] sig = Convert.FromBase64String(signatureBase64.Trim());
            using (RSACryptoServiceProvider rsa = NewRsa())
            using (SHA256 sha = SHA256.Create())
            {
                rsa.FromXmlString(publicXml);
                return rsa.VerifyData(data, sha, sig);
            }
        }
        catch { return false; }
    }

    public static string Sha256Hex(byte[] data)
    {
        using (SHA256 sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
    }

    public static Dictionary<string, string> ParseKv(string text)
    {
        Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in text.Replace("\r", "").Split(new char[] { '\n' }))
        {
            int i = raw.IndexOf('=');
            if (i > 0) d[raw.Substring(0, i).Trim()] = raw.Substring(i + 1).Trim();
        }
        return d;
    }

    public static string Get(Dictionary<string, string> d, string key)
    {
        string v;
        return d.TryGetValue(key, out v) ? v : "";
    }

    public static bool IsNewer(string candidate, string current)
    {
        try { return new Version(candidate) > new Version(current); }
        catch { return false; }
    }

    public static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

    // Master password: "pbkdf2$<iterations>$<salt hex>$<hash hex>" (PBKDF2-HMAC-SHA1, 32 bytes)
    private const int MasterIterations = 100000;

    public static string MakeMaster(string password)
    {
        byte[] salt = new byte[16];
        using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
        return "pbkdf2$" + MasterIterations + "$" + Hex(salt) + "$" + Hex(Derive(password, salt, MasterIterations));
    }

    public static bool VerifyMaster(string password, string stored)
    {
        try
        {
            string[] p = stored.Split(new char[] { '$' });
            if (p.Length != 4 || p[0] != "pbkdf2") return false;
            int iterations = int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture);
            byte[] salt = FromHex(p[2]);
            byte[] expected = FromHex(p[3]);
            byte[] actual = Derive(password, salt, iterations);
            if (actual.Length != expected.Length) return false;
            int diff = 0;
            for (int i = 0; i < actual.Length; i++) diff |= actual[i] ^ expected[i];
            return diff == 0;
        }
        catch { return false; }
    }

    private static byte[] Derive(string password, byte[] salt, int iterations)
    {
        using (Rfc2898DeriveBytes kdf = new Rfc2898DeriveBytes(password, salt, iterations))
            return kdf.GetBytes(32);
    }

    private static string Hex(byte[] b) { return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant(); }

    private static byte[] FromHex(string h)
    {
        byte[] b = new byte[h.Length / 2];
        for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(h.Substring(i * 2, 2), 16);
        return b;
    }
}
