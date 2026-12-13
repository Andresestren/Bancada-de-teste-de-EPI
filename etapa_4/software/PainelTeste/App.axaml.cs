using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using PainelTeste.ViewModels;
using PainelTeste.Views;

namespace PainelTeste;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var janela = new MainWindow();
            var shell  = new ShellViewModel();

            // O seletor de pasta do sistema só existe a partir de uma janela, e
            // nenhum ViewModel conhece janela. Então é a janela que entrega a
            // capacidade, e o ViewModel segue exercitável sem abrir interface.
            shell.Config.PedirPasta = async () =>
            {
                var escolhidas = await janela.StorageProvider.OpenFolderPickerAsync(
                    new FolderPickerOpenOptions
                    {
                        Title         = "Pasta em que os ensaios são gravados",
                        AllowMultiple = false,
                    });

                return escolhidas.FirstOrDefault()?.TryGetLocalPath();
            };

            janela.DataContext = shell;
            desktop.MainWindow = janela;

            // Solta a porta ao sair, com a busca automática parada antes: sem
            // isso ela poderia reabrir a porta no meio do fechamento.
            desktop.Exit += (_, _) => shell.Encerrar();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
