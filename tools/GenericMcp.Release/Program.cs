using System.Text;

if (args.Length != 1)
{
    Console.Error.WriteLine("GenericMcp.Release protected-journal.db < trusted-request.json");
    return 2;
}
try
{
    var request = Canonical.Parse(Console.In.ReadToEnd());
    using var ledger = new Ledger(args[0]);
    Console.OutputEncoding = new UTF8Encoding(false);
    Console.Write(Canonical.Encode(ledger.Run(request)) + "\n");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine("BLOCKED: " + (error is InvalidDataException ? error.Message : "invalid input or unavailable journal"));
    return 1;
}
