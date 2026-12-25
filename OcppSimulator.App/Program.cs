namespace OcppSimulator.App;

static class Program
{
    [STAThread]
    static async Task Main(string[] args)
    {
        // --session-server STATION_CODE → headless background server (internal)
        if (args.Length >= 2 && args[0] == "--session-server")
        {
            await ConsoleSession.RunServer(args[1]);
            return;
        }

        // --console STATION_CODE [commands...] → persistent session mode
        if (args.Length >= 2 && args[0] == "--console")
        {
            var stationCode = args[1];
            var remaining = args.Skip(2).ToArray();
            var exitCode = await ConsoleSession.Run(stationCode, remaining);
            Environment.Exit(exitCode);
            return;
        }

        // --batch <file> → connect all stations in background
        if (args.Length >= 2 && args[0] == "--batch")
        {
            await BatchConnect.Run(args[1]);
            return;
        }

        // Default: WinForms GUI
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
