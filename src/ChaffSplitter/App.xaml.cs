using System;
using System.IO;
using System.Windows;
using ChaffSplitter.Services;

namespace ChaffSplitter;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                string logPath = Path.Combine(SettingsService.AppDataFolder, "crash.log");
                File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {args.Exception}\r\n\r\n");
            }
            catch { }

            MessageBox.Show(
                $"Unexpected error:\n{args.Exception.Message}",
                "ChaffSplitter Error",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            args.Handled = true;
        };
    }
}
