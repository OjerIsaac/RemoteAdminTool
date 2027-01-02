// AuxWorkspaceBench/Program.cs
namespace AuxWorkspaceBench;

internal static class Program
{
 [STAThread]
 private static void Main()
 {
 ApplicationConfiguration.Initialize();
 Application.Run(new MainForm());
 }
}