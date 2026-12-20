using System.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Ajp.Remote.Client;

/// <summary>The icon next to the clock is always present while the app runs, so it is never reachable without a visible sign.</summary>
public partial class MainWindow
{
    private Forms.NotifyIcon? _tray;
    private bool _exitRequested;
    private bool _hideExplained;

    private void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Abrir", null, (_, _) => ShowFromTray());
        menu.Items.Add("Sair", null, (_, _) => ExitFromTray());
        _tray = new Forms.NotifyIcon
        {
            Icon = (Environment.ProcessPath is { } path ? Drawing.Icon.ExtractAssociatedIcon(path) : null) ?? Drawing.SystemIcons.Application,
            Text = "DeskLume",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                ShowFromTray();
            }
        };
    }

    internal void ShowFromTray()
    {
        if (_exitRequested)
        {
            return;
        }

        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void ExitFromTray()
    {
        _exitRequested = true;
        Close();
    }

    /// <summary>Windows is signing out: nothing may delay or cancel it.</summary>
    internal void PrepareForWindowsShutdown()
    {
        _exitRequested = true;
        _shutdownComplete = true;
    }

    private void HideToTray()
    {
        Hide();
        if (!_hideExplained)
        {
            _hideExplained = true;
            _tray?.ShowBalloonTip(
                5000, "DeskLume continua aberto", "Para fechar de vez, clique com o botão direito neste ícone e escolha Sair.", Forms.ToolTipIcon.Info);
        }
    }

    private void OnStartWithWindowsChanged(object sender, RoutedEventArgs e)
    {
        var enable = StartWithWindowsCheckBox.IsChecked == true;
        if (enable == _startsWithWindows)
        {
            return;
        }

        if (enable && !_remember)
        {
            StartWithWindowsCheckBox.IsChecked = false;
            SetStatus("O ID não pôde ser gravado neste PC. Feche e abra o DeskLume de novo.", isError: true);
            return;
        }

        if (enable ? StartupRegistration.TryEnable() : StartupRegistration.TryDisable())
        {
            _startsWithWindows = enable;
            SetStatus(enable ? "O DeskLume vai abrir quando você entrar no Windows." : "O DeskLume não abre mais com o Windows.");
        }
        else
        {
            StartWithWindowsCheckBox.IsChecked = _startsWithWindows;
            SetStatus("O Windows não permitiu mudar a inicialização.", isError: true);
        }
    }
}
