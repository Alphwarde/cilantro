namespace CrackMe;

public static class Program
{
    public static int Main(string[] args)
    {
        if (License.IsLicensed())
        {
            Console.WriteLine("Licensed!");
            return 0;
        }

        if (args.Length == 1 && KeyChecker.Validate(args[0]))
        {
            Console.WriteLine("Correct!");
            return 0;
        }

        Console.WriteLine("Nope.");
        return 1;
    }
}

public static class License
{
    public static bool IsLicensed() => false;
}

public static class KeyChecker
{
    private static readonly byte[] Secret = [0x2b, 0x2e, 0x24, 0x2d, 0x30, 0x25, 0x27];

    public static bool Validate(string key)
    {
        if (key.Length != Secret.Length) return false;
        for (int i = 0; i < key.Length; i++)
            if ((key[i] ^ 0x42) != Secret[i]) return false;
        return true;
    }
}
