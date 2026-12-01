using System.Diagnostics;
using SaveVault.Core;
using SaveVault.Core.Agent;

namespace SaveVault.Agent;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(initiallyOwned: true, @"Local\SaveVault.Agent", out var isFirst);
        if (!isFirst)
            return; // já está rodando

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext());
    }
}

/// <summary>Ícone na bandeja + o loop do agente rodando em segundo plano.</summary>
sealed class TrayContext : ApplicationContext, IAgentNotifier
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly CancellationTokenSource _cts = new();
    private readonly SynchronizationContext _ui;
    private AgentService? _agent;

    public TrayContext()
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _statusItem = new ToolStripMenuItem("Iniciando...") { Enabled = false };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Fazer backup agora", null, (_, _) =>
        {
            _agent?.RequestFullCycle();
            Status("Backup solicitado...");
        });
        menu.Items.Add("Abrir log", null, (_, _) => Open(AppPaths.LogFile));
        menu.Items.Add("Abrir configuração", null, (_, _) => Open(AppPaths.ConfigFile));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => Exit());

        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "SaveVault",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => Open(AppPaths.LogFile);

        _ = RunAgentAsync();
    }

    private async Task RunAgentAsync()
    {
        var config = ClientConfig.Load();
        if (!config.IsServerConfigured)
        {
            Notify("SaveVault não configurado",
                "Rode no terminal: savevault config --server http://IP:5780 --key SUA_CHAVE e reinicie o agente.", isError: true);
            Status("Servidor não configurado");
            return;
        }

        _agent = new AgentService(config, this);
        try
        {
            await Task.Run(() => _agent.RunAsync(_cts.Token));
        }
        catch (Exception ex)
        {
            Log.Error("Agente parou", ex);
            Notify("SaveVault parou", ex.Message, isError: true);
            Status("Parado por erro — veja o log");
        }
    }

    public void Notify(string title, string message, bool isError = false) =>
        _ui.Post(_ => _icon.ShowBalloonTip(5000, title, message, isError ? ToolTipIcon.Warning : ToolTipIcon.Info), null);

    public void Status(string text) => _ui.Post(_ =>
    {
        _statusItem.Text = text;
        var tip = "SaveVault — " + text;
        _icon.Text = tip.Length > 127 ? tip[..127] : tip; // limite do Windows
    }, null);

    private static void Open(string path)
    {
        if (File.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private void Exit()
    {
        _cts.Cancel();
        _icon.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _icon.Dispose();
            _cts.Dispose();
        }
        base.Dispose(disposing);
    }
}
