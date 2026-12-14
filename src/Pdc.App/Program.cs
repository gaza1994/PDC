using Velopack;

namespace Pdc.App;

public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Velopack's hooks run first: on install, update or uninstall it does its work and exits here.
        VelopackApp.Build().Run();
        XamlGeneratedProgram.XamlGeneratedMain();
    }
}
