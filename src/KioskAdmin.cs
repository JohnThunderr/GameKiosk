// KioskAdmin - supplier's tool for KioskUser (the customer program). Keep it, and the private key, in the office only.
//
//   KioskAdmin keygen
//       Creates kioskadmin-private.xml (SECRET - back it up, never upload) and update-key.pub
//       (put next to KioskUser.exe when installing a station).
//
//   KioskAdmin release <KioskUser.exe> [--url https://new-website]
//       Creates publish\stable\KioskUser.exe, manifest.txt, manifest.sig.
//       Upload the "stable" folder to the GitHub repository. Use the same exe with --url to change only the website.
//
//   KioskAdmin unlock <STATIONID> [--hours 24]
//       Creates publish\unlock\<STATIONID>.txt and .sig: a one-time approval for a forgotten password.
//       Upload the "unlock" folder to the GitHub repository. Delete the files there afterwards.
//
//   KioskAdmin release <KioskUser.exe> --token-file github-token.txt
//       Also sends a new read-only GitHub token (private repository), before the old one expires.
//
//   Options: --key <file> (default kioskadmin-private.xml next to KioskAdmin.exe), --out <folder> (default publish)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

public static class KioskAdmin
{
    public static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception ex) { Console.Error.WriteLine("ERROR: " + ex.Message); return 1; }
    }

    private static string Opt(string[] args, string name, string def)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return def;
    }

    private static string ToolDir()
    {
        return Path.GetDirectoryName(Path.GetFullPath(Assembly.GetExecutingAssembly().Location));
    }

    private static void Usage()
    {
        Console.WriteLine("KioskAdmin keygen");
        Console.WriteLine("KioskAdmin release <KioskUser.exe> [--url https://website]");
        Console.WriteLine("KioskAdmin unlock <STATIONID> [--hours 24]");
        Console.WriteLine("Options: --key <private key file>  --out <output folder>  --token-file <new github-token.txt> (release only)");
    }

    private static long Serial()
    {
        return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
    }

    private static int Run(string[] args)
    {
        if (args.Length == 0) { Usage(); return 1; }
        string cmd = args[0].ToLowerInvariant();
        string keyFile = Path.GetFullPath(Opt(args, "--key", Path.Combine(ToolDir(), "kioskadmin-private.xml")));
        string outDir = Path.GetFullPath(Opt(args, "--out", "publish"));

        if (cmd == "keygen")
        {
            string pubFile = Path.Combine(Path.GetDirectoryName(keyFile), "update-key.pub");
            if (File.Exists(keyFile)) throw new Exception(keyFile + " already exists. Delete it first only if you really want a new key (stations installed with the old key will stop accepting updates).");
            string priv, pub;
            Signing.NewKeyPair(out priv, out pub);
            File.WriteAllText(keyFile, priv, Signing.Utf8NoBom);
            File.WriteAllText(pubFile, pub, Signing.Utf8NoBom);
            Console.WriteLine("Private key: " + keyFile + "   <- SECRET. Back it up. Never upload or send it.");
            Console.WriteLine("Public key:  " + pubFile + "   <- put next to KioskUser.exe when installing.");
            return 0;
        }

        if (!File.Exists(keyFile)) throw new Exception("Private key not found: " + keyFile + " (run: KioskAdmin keygen)");
        string privateXml = File.ReadAllText(keyFile);

        if (cmd == "release")
        {
            if (args.Length < 2) { Usage(); return 1; }
            string exePath = Path.GetFullPath(args[1]);
            Version v = AssemblyName.GetAssemblyName(exePath).Version;
            string version = v.Major + "." + v.Minor + "." + v.Build;
            byte[] exe = File.ReadAllBytes(exePath);
            string url = Opt(args, "--url", "");
            if (url.Length > 0)
            {
                Uri u;
                if (!Uri.TryCreate(url, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https"))
                    throw new Exception("--url must be a full address, e.g. https://nfsu2.xyz");
            }

            StringBuilder m = new StringBuilder();
            m.Append("Type=Release\n");
            m.Append("Version=" + version + "\n");
            m.Append("Serial=" + Serial().ToString(CultureInfo.InvariantCulture) + "\n");
            m.Append("Published=" + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) + "\n");
            m.Append("ExeSha256=" + Signing.Sha256Hex(exe) + "\n");
            if (url.Length > 0) m.Append("Url=" + url + "\n");
            string token = Opt(args, "--token-file", "");
            if (token.Length > 0) m.Append("Token=" + File.ReadAllText(token).Trim() + "\n");   // new read-only token for a private repository
            byte[] manifest = Signing.Utf8NoBom.GetBytes(m.ToString());

            string dir = Path.Combine(outDir, "stable");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "KioskUser.exe"), exe);
            File.WriteAllBytes(Path.Combine(dir, "manifest.txt"), manifest);
            File.WriteAllText(Path.Combine(dir, "manifest.sig"), Signing.Sign(manifest, privateXml), Encoding.ASCII);
            Console.WriteLine("Release " + version + (url.Length > 0 ? ", website " + url : "") + " written to " + dir);
            Console.WriteLine("Upload the three files to the repository folder \"stable\" (replace the old ones).");
            return 0;
        }

        if (cmd == "unlock")
        {
            if (args.Length < 2) { Usage(); return 1; }
            string station = args[1].Trim().ToUpperInvariant();
            if (station.Length != 6) throw new Exception("Station ID has 6 characters, e.g. K7Q2MX");
            int hours = int.Parse(Opt(args, "--hours", "24"), CultureInfo.InvariantCulture);
            if (hours < 1 || hours > 168) throw new Exception("--hours must be 1-168");

            byte[] nb = new byte[12];
            using (System.Security.Cryptography.RandomNumberGenerator rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(nb);
            string nonce = BitConverter.ToString(nb).Replace("-", "").ToLowerInvariant();

            StringBuilder t = new StringBuilder();
            t.Append("Type=Unlock\n");
            t.Append("Station=" + station + "\n");
            t.Append("Expires=" + DateTime.UtcNow.AddHours(hours).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) + "\n");
            t.Append("Nonce=" + nonce + "\n");
            byte[] token = Signing.Utf8NoBom.GetBytes(t.ToString());

            string dir = Path.Combine(outDir, "unlock");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, station + ".txt"), token);
            File.WriteAllText(Path.Combine(dir, station + ".sig"), Signing.Sign(token, privateXml), Encoding.ASCII);
            Console.WriteLine("Approval for station " + station + " (valid " + hours + " h, one use) written to " + dir);
            Console.WriteLine("Upload both files to the repository folder \"unlock\". The station unlocks within about 30 s to 5 min.");
            return 0;
        }

        Usage();
        return 1;
    }
}
