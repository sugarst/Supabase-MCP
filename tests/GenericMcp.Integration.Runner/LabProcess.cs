using System.Diagnostics;
using System.Text;

internal delegate Task<string> LabCommand(string[] args,string? input,CancellationToken stop);

internal static class LabProcess
{
    internal static LabCommand Bind(string program) => async (args,input,stop) =>
    {
        stop.ThrowIfCancellationRequested();
        var info=new ProcessStartInfo(program)
        {
            CreateNoWindow=true,UseShellExecute=false,RedirectStandardOutput=true,
            RedirectStandardError=true,RedirectStandardInput=true,StandardInputEncoding=new UTF8Encoding(false)
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var child=Process.Start(info) ?? throw new InvalidOperationException();
        try
        {
            var output=child.StandardOutput.ReadToEndAsync(stop);
            var errors=child.StandardError.BaseStream.CopyToAsync(Stream.Null,stop);
            if (input!=null) await child.StandardInput.WriteAsync(input.AsMemory(),stop);
            child.StandardInput.Close();
            await Task.WhenAll(child.WaitForExitAsync(stop),output,errors);
            if (child.ExitCode!=0) throw new InvalidOperationException("Lab command failed.");
            return (await output).Trim();
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree:true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    };
}
