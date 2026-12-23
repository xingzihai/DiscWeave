using DiscImageStudio.Core;

namespace DiscImageStudio.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            Console.WriteLine("DiscWeave | based on Disc Image Studio | experimental Linux and macOS CLI for offline CD, DVD and Blu-ray image generation");
            Console.WriteLine("Usage: disc-image-studio COMMAND [OPTIONS]");
            Console.WriteLine("  dvd-blend --request PATH    Plan or export a three-tone data DVD from JSON");
            Console.WriteLine("  dvd-presets PATH           Read DIS DVD presets or a .calibration.json session");
            foreach (IOpticalDiscModule module in ConsoleModuleRunner.Catalog.Modules)
            {
                Console.WriteLine($"\n{module.Descriptor.DisplayName}");
                foreach (DiscCommandDescriptor command in module.Descriptor.Commands)
                    Console.WriteLine($"  {command.Name,-20} {command.Description}");
            }
            return 0;
        }

        try
        {
            if (args[0] == "dvd-presets")
            {
                if (args.Length != 2) throw new ArgumentException("Usage: dvd-presets PATH");
                Console.WriteLine(DvdProfiles.Read(args[1]));
                return 0;
            }
            if (args[0] == "dvd-blend")
            {
                if (args.Length != 3 || args[1] != "--request")
                    throw new ArgumentException("Usage: disc-image-studio dvd-blend --request PATH");
                using var stop = new CancellationTokenSource();
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
                Dvd.DvdBlend.Run(args[2], stop.Token);
                return 0;
            }
            return ConsoleModuleRunner.Run(args);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"error: {error.Message}");
            return 1;
        }
    }
}
