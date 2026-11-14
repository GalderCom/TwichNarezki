
using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Threading.Tasks;

namespace TwichNarezki
{
    public partial class App : Application
    {
        private static readonly string LogFile =
            @"D:\TwichNarezki\error.log";

        public App()
        {
            DispatcherUnhandledException += (sender, e) =>
            {
                WriteError("WPF Dispatcher", e.Exception);
                MessageBox.Show(
                    e.Exception.ToString(),
                    "Ошибка приложения",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);

                e.Handled = true;
            };

            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            {
                WriteError("AppDomain", e.ExceptionObject as Exception);
            };

            TaskScheduler.UnobservedTaskException += (sender, e) =>
            {
                WriteError("Unobserved Task", e.Exception);
                e.SetObserved();
            };
        }

        private static void WriteError(string source, Exception? exception)
        {
            try
            {
                Directory.CreateDirectory(@"D:\TwichNarezki");

                File.AppendAllText(
                    LogFile,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}\n" +
                    $"{exception}\n\n",
                    Encoding.UTF8);
            }
            catch
            {
                // Не допускаем повторного сбоя при записи лога.
            }
        }
    }
}
