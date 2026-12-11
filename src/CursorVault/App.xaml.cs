using System.Windows;

namespace CursorVault;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        try { Services.PortableModeService.CompletePendingMigration(); }
        catch (System.Exception ex)
        {
            MessageBox.Show(ex.Message, "CursorVault", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        base.OnStartup(e);
    }
}
