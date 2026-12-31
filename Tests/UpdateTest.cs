using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using MultiAudioRouter.Services;

internal static class UpdateTest
{
    public static async Task Run(Action<bool,string> check)
    {
        check(UpdateVersion.Newer("1.3.0","1.3.0-beta.10",false), "stable replaces preview");
        check(UpdateVersion.Newer("1.3.0-beta.10","1.3.0-beta.2",true), "numeric beta ordering");
        check(!UpdateVersion.Newer("1.4.0-beta.1","1.3.0",false), "stable excludes beta");
        check(!UpdateVersion.Newer("1.2.9","1.3.0",true) &&
              !UpdateVersion.Newer("1.3.0","1.3.0",true), "no downgrade or reinstall");
        check(!UpdateVersion.Newer("../2.0.0","1.3.0",true), "reject malformed tag");
        check(!UpdateVersion.Due(DateTimeOffset.UtcNow) &&
              UpdateVersion.Due(DateTimeOffset.UtcNow.AddHours(-25)), "daily check interval");
        var root = Directory.CreateTempSubdirectory("SoundOS-update-").FullName;
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var pub = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            var bytes = "dummy payload"u8.ToArray();
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new UpdateManifest("2.0.0",bytes.Length,
                Convert.ToHexString(SHA256.HashData(bytes)),"Release notes"));
            var sig = key.SignData(manifest, HashAlgorithmName.SHA256);
            var m = UpdateFeed.Verify(manifest,sig,pub,"2.0.0");
            check(m.Notes=="Release notes","signed notes and metadata");
            bool Reject(Action action)
            {
                try { action(); return false; }
                catch (Exception ex) when (ex is InvalidDataException or CryptographicException) { return true; }
            }
            check(Reject(()=>UpdateFeed.Verify(manifest,sig,pub,"2.0.1")), "reject mismatched tag");
            sig[0]^=1;
            check(Reject(()=>UpdateFeed.Verify(manifest,sig,pub,"2.0.0")), "reject invalid signature");
            sig[0]^=1;
            var files = new UpdateFiles(root,Path.Combine(root,"settings.json"));
            File.WriteAllText(files.Target,"old");
            File.WriteAllText(files.Settings,"profiles");
            File.WriteAllBytes(files.Pending,bytes);
            check(UpdateFeed.ValidPayload(files.Pending,m),"verified staged bytes");
            File.WriteAllBytes(files.Pending,new byte[bytes.Length]);
            check(!UpdateFeed.ValidPayload(files.Pending,m),"reject same-size tampering");
            File.WriteAllBytes(files.Pending,bytes);
            bool ok = UpdateInstaller.Swap(files,m,()=>{
                File.WriteAllText(files.Settings,"changed");
                return false;
            });
            check(!ok && File.ReadAllText(files.Target)=="old" && File.ReadAllText(files.Settings)=="profiles",
                "failed start restores executable and settings");
            File.WriteAllBytes(files.Pending,bytes);
            ok = UpdateInstaller.Swap(files,m,()=>true);
            check(ok && File.ReadAllBytes(files.Target).SequenceEqual(bytes) &&
                File.ReadAllText(files.Backup)=="old","healthy start retains previous version");
            await FeedTest.Run(check,root,bytes,manifest,sig,pub);
        }
        finally { Directory.Delete(root,true); }
    }
}
