using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MultiAudioRouter.Services;

internal static class UpdateVersion
{
    internal static readonly string Current = typeof(UpdateVersion).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    internal static bool Due(DateTimeOffset? last) => last is null || last > DateTimeOffset.UtcNow ||
        DateTimeOffset.UtcNow - last >= TimeSpan.FromHours(24);

    private static (int,int,int,int,int)? Parse(string value)
    {
        var match = Regex.Match(value, @"\A(0|[1-9][0-9]{0,7})\.(0|[1-9][0-9]{0,7})\.(0|[1-9][0-9]{0,7})(?:-(preview|beta|rc)\.(0|[1-9][0-9]{0,7}))?\z");
        if (!match.Success) return null;
        int N(int i) => int.Parse(match.Groups[i].Value, System.Globalization.CultureInfo.InvariantCulture);
        int rank = match.Groups[4].Value switch { "preview"=>0,"beta"=>1,"rc"=>2,_=>3 };
        return (N(1),N(2),N(3),rank,rank==3 ? 0 : N(5));
    }

    internal static bool Newer(string candidate,string current,bool beta) =>
        Parse(candidate) is { } v && (beta || v.Item4==3) && Parse(current) is { } installed && v.CompareTo(installed)>0;
}

internal sealed record UpdateManifest(string Version,long Size,string Sha256,string Notes);
internal sealed record UpdateOffer(UpdateManifest Info,byte[] Document,byte[] Signature);

internal sealed class UpdateFeed(HttpClient http,string publicKey)
{
    internal const string History = "https://github.com/Emrerkul/SoundOS/releases";
    private const string Api = "https://api.github.com/repos/Emrerkul/SoundOS/releases";
    private sealed record Release([property:JsonPropertyName("tag_name")] string Tag,
        [property:JsonPropertyName("draft")] bool Draft,[property:JsonPropertyName("prerelease")] bool Preview);
    private static string Asset(string v,string name) => $"{History}/download/v{v}/SoundOS.{name}";

    internal static UpdateManifest Verify(byte[] json,byte[] signature,string key,string version)
    {
        using var signer = ECDsa.Create();
        signer.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key),out _);
        if (json.Length>65536 || signature.Length!=64 || !signer.VerifyData(json,signature,HashAlgorithmName.SHA256))
            throw new CryptographicException();
        var m=JsonSerializer.Deserialize<UpdateManifest>(json);
        if (m is null || m.Version!=version || m.Size is <1 or >536870912 || m.Notes is null ||
            m.Notes.Length>8000 || m.Sha256 is null || !Regex.IsMatch(m.Sha256,@"\A[A-F0-9]{64}\z"))
            throw new InvalidDataException();
        return m;
    }

    internal static bool ValidPayload(string path,UpdateManifest m)
    {
        using var stream=File.OpenRead(path);
        return stream.Length==m.Size && Convert.ToHexString(SHA256.HashData(stream))==m.Sha256;
    }

    private async Task Read(string url,Stream output,long limit,IProgress<int>? progress,CancellationToken token)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,url);
        request.Headers.UserAgent.ParseAdd("SoundOS/"+UpdateVersion.Current);
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength>limit) throw new InvalidDataException();
        await using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer=new byte[65536];
        long count=0;
        int prior=-1;
        while (true)
        {
            int n=await input.ReadAsync(buffer,token).ConfigureAwait(false);
            if (n==0) break;
            count+=n;
            if (count>limit) throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0,n),token).ConfigureAwait(false);
            int percent=(int)(100*count/limit);
            if (prior!=percent) progress?.Report(prior=percent);
        }
    }

    private async Task<byte[]> Bytes(string url,int max,CancellationToken token)
    {
        using var ms=new MemoryStream();
        await Read(url,ms,max,null,token).ConfigureAwait(false);
        return ms.ToArray();
    }

    internal async Task<UpdateOffer?> Check(bool beta,CancellationToken token)
    {
        string best=UpdateVersion.Current;
        var releases=JsonSerializer.Deserialize<Release[]>(await Bytes(Api+"?per_page=100",8388608,token).ConfigureAwait(false))
            ?? throw new InvalidDataException();
        foreach (var r in releases)
        {
            if (r is null || r.Draft || (!beta && r.Preview) || r.Tag is not {Length:>1} || r.Tag[0]!='v') continue;
            if (UpdateVersion.Newer(r.Tag[1..],best,beta)) best=r.Tag[1..];
        }
        if (best==UpdateVersion.Current) return null;
        var json=await Bytes(Asset(best,"update.json"),65536,token).ConfigureAwait(false);
        var sig=await Bytes(Asset(best,"update.sig"),64,token).ConfigureAwait(false);
        return new(Verify(json,sig,publicKey,best),json,sig);
    }

    internal async Task Download(UpdateOffer offer,UpdateFiles files,IProgress<int>? progress,CancellationToken token)
    {
        var m=Verify(offer.Document,offer.Signature,publicKey,offer.Info.Version);
        string temp=files.Pending+"."+Guid.NewGuid().ToString("N");
        try
        {
            await using (var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
                await Read(Asset(m.Version,"exe"),output,m.Size,progress,token).ConfigureAwait(false);
            if (!ValidPayload(temp,m)) throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            File.Move(temp,files.Pending,true);
            files.Store(offer);
        }
        finally { File.Delete(temp); }
    }
}
