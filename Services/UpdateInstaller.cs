using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Threading;

namespace MultiAudioRouter.Services;

internal sealed record UpdateFiles(string Folder,string Settings)
{
    internal string Target => Path.Combine(Folder,"SoundOS.exe");
    internal string Pending => Target+".pending";
    internal string Backup => Target+".previous";
    internal string Helper => Target+".updater.exe";
    internal string SettingsBackup => Settings+".before-update";
    internal string Result => Target+".update-result";
    internal static UpdateFiles Local => new(AppContext.BaseDirectory, SettingsService.SettingsFilePath);
    internal void Store(UpdateOffer offer)
    {
        File.WriteAllBytes(Pending+".json",offer.Document);
        File.WriteAllBytes(Pending+".sig",offer.Signature);
    }
    internal UpdateOffer Load(string version)
    {
        if (new FileInfo(Pending+".json").Length>65536 || new FileInfo(Pending+".sig").Length!=64)
            throw new InvalidDataException();
        var doc=File.ReadAllBytes(Pending+".json");
        var sig=File.ReadAllBytes(Pending+".sig");
        return new(UpdateFeed.Verify(doc,sig,UpdateKey.Public,version),doc,sig);
    }
}

internal static class UpdateInstaller
{
    // The published single-file application doubles as the short-lived helper.
    // Neither the installation directory nor executable names come from the feed.
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "An empty assembly location is intentional to exclude multi-file debug builds.")]
    internal static bool Portable => string.Equals(Environment.ProcessPath,UpdateFiles.Local.Target,
        StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(typeof(UpdateInstaller).Assembly.Location);

    internal static bool Swap(UpdateFiles files,UpdateManifest info,Func<bool> start)
    {
        if (!UpdateFeed.ValidPayload(files.Pending,info)) throw new InvalidDataException();
        bool settings=File.Exists(files.Settings);
        if (settings) File.Copy(files.Settings,files.SettingsBackup,true);
        File.Replace(files.Pending,files.Target,files.Backup);
        bool healthy=false;
        try
        {
            if (UpdateFeed.ValidPayload(files.Target,info)) healthy=start();
            return healthy;
        }
        finally
        {
            if (!healthy)
            {
                File.Replace(files.Backup,files.Target,null);
                if (settings) File.Copy(files.SettingsBackup,files.Settings,true);
                else if (File.Exists(files.Settings)) File.Move(files.Settings,files.Settings+".failed-update",true);
            }
        }
    }

    private static Process Launch(string exe,params string[] args)
    {
        var psi=new ProcessStartInfo(exe){UseShellExecute=false,WorkingDirectory=AppContext.BaseDirectory};
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return Process.Start(psi) ?? throw new IOException();
    }

    internal static void EnsureSpace(UpdateFiles files,long download)
    {
        string? root=Path.GetPathRoot(files.Target);
        if (root is null || root.StartsWith(@"\\")) throw new IOException();
        long required=download+new FileInfo(files.Target).Length+16*1024*1024;
        if (new DriveInfo(root).AvailableFreeSpace<required) throw new IOException();
    }

    internal static async Task Begin(string version,Func<bool> audioBusy,CancellationToken cancellation)
    {
        var files=UpdateFiles.Local;
        if (!Portable || !UpdateVersion.Newer(version,UpdateVersion.Current,true)) throw new InvalidOperationException();
        EnsureSpace(files,0);
        await Task.Run(()=>File.Copy(files.Target,files.Helper,true),cancellation);
        string token=Guid.NewGuid().ToString("N");
        using var started=new EventWaitHandle(false,EventResetMode.ManualReset,"Local\\SoundOS-apply-"+token);
        using var approved=new EventWaitHandle(false,EventResetMode.ManualReset,"Local\\SoundOS-go-"+token);
        using var helper=Launch(files.Helper,"--apply-update",Environment.ProcessId.ToString(),version,token);
        while (!started.WaitOne(0))
        {
            if (helper.HasExited) throw new IOException();
            await Task.Delay(100,cancellation);
        }
        cancellation.ThrowIfCancellationRequested();
        if (audioBusy()) throw new InvalidOperationException();
        approved.Set();
    }

    internal static bool Apply(string[] args)
    {
        if (args is not ["--apply-update",var id,var version,var token]) return false;
        if (!Guid.TryParseExact(token,"N",out _)) return true;
        var f=UpdateFiles.Local;
        if (!string.Equals(Environment.ProcessPath,f.Helper,StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(id,out int pid) || !UpdateVersion.Newer(version,UpdateVersion.Current,true)) return true;
        bool accepted=false;
        try
        {
            using var parent=Process.GetProcessById(pid);
            if (!string.Equals(parent.MainModule?.FileName,f.Target,StringComparison.OrdinalIgnoreCase)) return true;
            using var started=EventWaitHandle.OpenExisting("Local\\SoundOS-apply-"+token);
            using var approved=EventWaitHandle.OpenExisting("Local\\SoundOS-go-"+token);
            var m=f.Load(version).Info;
            if (!UpdateFeed.ValidPayload(f.Pending,m)) return true;
            started.Set();
            if (!approved.WaitOne(30000) || !parent.WaitForExit(45000)) return true;
            accepted=true;
            if (Swap(f,m,()=>StartAndWait(f.Target))) return true;
        }
        catch (Exception) { /* keep the original on verification or sharing failures */ }
        if (!accepted) return true;
        try { File.WriteAllText(f.Result,"failed"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        try { using var restored=Launch(f.Target); } catch (Exception) { }
        return true;
    }

    private static bool StartAndWait(string target)
    {
        string token=Guid.NewGuid().ToString("N");
        using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,"Local\\SoundOS-"+token);
        using var child=Launch(target,"--update-health",token);
        for (int i=0;i<600;i++)
        {
            if (child.WaitForExit(100)) return false;
            if (ready.WaitOne(0)) return !child.HasExited;
        }
        // Only the newly launched child can time out here.
        if (!child.HasExited) child.Kill();
        child.WaitForExit(5000);
        return false;
    }

    internal static async void ReportReady(string[] args,Dispatcher dispatcher)
    {
        if (args is not ["--update-health",var token] || !Guid.TryParseExact(token,"N",out _)) return;
        var startup = Task.Delay(4000);
        bool healthy;
        try { healthy = await Task.Run(Audio.AudioSelfTest.Run); }
        catch (Exception) { healthy = false; }
        if (!healthy)
        {
            // Exit without signalling readiness so the helper restores the backup.
            System.Windows.Application.Current.Shutdown(1);
            return;
        }
        await startup;
        if (dispatcher.HasShutdownStarted || App.IsShuttingDown) return;
        try
        {
            using var ready=EventWaitHandle.OpenExisting("Local\\SoundOS-"+token);
            ready.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { }
        catch (UnauthorizedAccessException) { }
    }
}
