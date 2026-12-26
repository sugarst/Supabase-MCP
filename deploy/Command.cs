using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;

internal static class Command
{
    public static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    public static HttpMessageHandler RegistryTransport(string ca)
    {
        var chain = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust };
        chain.CustomTrustStore.ImportFromPemFile(ca);
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        handler.SslOptions.CertificateChainPolicy = chain;
        return handler;
    }

    public static async Task<string> Run(string program, string[] arguments, string? input = null,
        int seconds = 120, string? cwd = null, bool capture = true, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            WorkingDirectory = cwd ?? Environment.CurrentDirectory,
            RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false),
            RedirectStandardOutput = capture, RedirectStandardError = capture
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException($"Cannot start {program}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        using var kill = deadline.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        // Drain both streams before waiting. Diagnostics from these tools can contain private data.
        var stdout = capture ? process.StandardOutput.ReadToEndAsync() : Task.FromResult("");
        var stderr = capture ? process.StandardError.BaseStream.CopyToAsync(Stream.Null) : Task.CompletedTask;
        using (var stdin = process.StandardInput)
            if (input != null) await stdin.WriteAsync(input.AsMemory(), deadline.Token);
        await process.WaitForExitAsync(deadline.Token);
        await stderr;
        deadline.Token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new IOException($"{program} exited with {process.ExitCode}");
        return await stdout;
    }
}
