using System.IO;
using System.Net;
using System.Net.Http;
using MultiAudioRouter.Services;

internal static class FeedTest
{
    private sealed class Fixture(Func<string,byte[]> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var uri=request.RequestUri!;
            if (uri.Scheme!="https" || uri.Host is not ("api.github.com" or "github.com")) throw new Exception();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(reply(uri.AbsolutePath))});
        }
    }

    public static async Task Run(Action<bool,string> check,string root,byte[] bytes,byte[] doc,byte[] sig,string key)
    {
        var index="""[{"tag_name":"v2.1.0","draft":true},{"tag_name":"v3.0.0-beta.2","prerelease":true},{"tag_name":"v2.0.0"},{"tag_name":"v1.1.0"}]"""u8.ToArray();
        var payload=bytes;
        using var client=new HttpClient(new Fixture(path=>path switch {
            "/repos/Emrerkul/SoundOS/releases"=>index,
            "/Emrerkul/SoundOS/releases/download/v2.0.0/SoundOS.update.json"=>doc,
            "/Emrerkul/SoundOS/releases/download/v2.0.0/SoundOS.update.sig"=>sig,
            "/Emrerkul/SoundOS/releases/download/v2.0.0/SoundOS.exe"=>payload,
            _=>throw new Exception(path)
        }));
        var feed=new UpdateFeed(client,key);
        var offer=await feed.Check(false,default);
        check(offer?.Info.Version=="2.0.0","offline GitHub fixture filters draft and beta");
        var files=new UpdateFiles(root,Path.Combine(root,"settings.json"));
        await feed.Download(offer!,files,null,default);
        check(File.ReadAllBytes(files.Pending).SequenceEqual(bytes),"staging verified download");
        foreach (var bad in new[]{new byte[bytes.Length+1],new byte[bytes.Length],new byte[1]})
        {
            payload=bad;
            bool blocked=false;
            try {await feed.Download(offer!,files,null,default);}
            catch(InvalidDataException){blocked=true;}
            check(blocked && File.ReadAllBytes(files.Pending).SequenceEqual(bytes),"invalid download preserves staging "+bad.Length);
        }
        index="[]"u8.ToArray();
        check(await feed.Check(true,default)==null,"no published versions");
    }
}
