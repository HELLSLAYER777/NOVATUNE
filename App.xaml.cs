using System.IO;
using System.Windows;
namespace NovaTune;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            Report(e.Exception);
            e.Handled = true;
            if (MainWindow is null) Shutdown(1);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Report(e.Exception); e.SetObserved(); };
    }

    // Writes Documents\novatune-crash.log and shows the error, so a failed start is never silent.
    static void Report(Exception? ex)
    {
        var text = $"{DateTime.Now:O}\n{ex}\n\n";
        try
        {
            File.AppendAllText(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "novatune-crash.log"), text);
        }
        catch { }
        MessageBox.Show(text, "NovaTune error (also saved to Documents\\novatune-crash.log)");
    }
}
