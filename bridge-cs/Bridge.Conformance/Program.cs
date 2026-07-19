// Conformance CLI (PROTOCOL.md §8) — see the Rust twin for the contract.
using Bridge;

if (args.Length != 1)
{
    Console.Error.WriteLine("usage: conformance <vectors-dir>");
    return 1;
}

var files = Directory.GetFiles(args[0], "*.bin");
Array.Sort(files, StringComparer.Ordinal);

bool failed = false;
foreach (var path in files)
{
    string name = Path.GetFileName(path);
    byte[] bytes = File.ReadAllBytes(path);
    try
    {
        var frame = Wire.Decode(bytes);
        if (!Wire.Encode(frame).AsSpan().SequenceEqual(bytes))
        {
            Console.WriteLine($"{name}: RE-ENCODE MISMATCH");
            failed = true;
        }
        else
        {
            Console.WriteLine($"{name}: {Wire.Canonical(frame)}");
        }
    }
    catch (Exception)
    {
        Console.WriteLine($"{name}: REJECTED");
    }
}
return failed ? 1 : 0;
