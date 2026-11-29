using System.IO;
using System.Net.Http;
using Suite.Updater;

using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
namespace MarkdownLab;
public partial class MainWindow
{
    private static readonly HttpClient updateHttp = new(){Timeout=TimeSpan.FromMinutes(3)};
    private bool checkingUpdate;
    private const string ReleasePage="https://github.com/Farga-Studios/MarkdownLab/releases/latest";
    private async void CheckUpdates_Click(object sender,RoutedEventArgs e)=>await CheckUpdatesAsync(true);
    private async Task CheckUpdatesAsync(bool manual)
    {
        if(checkingUpdate)return;
        checkingUpdate=true;
        try
        {
            var assembly=Assembly.GetExecutingAssembly();
            using var keyStream=assembly.GetManifestResourceStream("MarkdownLab.Updates.PublicKey.pem");
            if(keyStream is null){if(manual)UpdateNotice(L.T("La firma de actualizaciones aún no está configurada."));return;}
            using var reader=new StreamReader(keyStream);
            var publicKey=await reader.ReadToEndAsync();
            var client=new UpdateClient(updateHttp,new Uri("https://raw.githubusercontent.com/Farga-Studios/MarkdownLab/main/channels/stable/update.json"),publicKey,"MarkdownLab","stable");
            var version=assembly.GetName().Version??new Version(0,0,0);
            var running=new Version(version.Major,version.Minor,Math.Max(0,version.Build));
            var folder=Path.Combine(WorkspaceFolder,"updates");
            if(InstallerHandoff.IsInstalled(AppContext.BaseDirectory,"Sealsworn.MarkdownLab"))
            {
                using var session=UpdateSessionLock.Acquire(folder);
                var recovery=new UpdateRecovery(new UpdateJournal(folder,"MarkdownLab"));
                var assessment=recovery.Assess(running);
                if(assessment.Status is not (RecoveryStatus.NoTransaction or RecoveryStatus.Healthy or RecoveryStatus.Aborted or RecoveryStatus.RolledBack))
                {
                    StatusText.Text=L.T("Una actualización requiere recuperación.");
                    if(manual) await HandleRecoveryAsync(assessment,recovery,new VerifiedPackageStore(Path.Combine(folder,"packages"),publicKey,"MarkdownLab","stable"),running,folder);
                    return;
                }
            }
            if (manual) StatusText.Text = L.T("Buscando actualizaciones…");
            UpdateManifest? manifest;
            try { manifest=await client.CheckAsync(running); }
            catch(HttpRequestException ex) when(ex.StatusCode==System.Net.HttpStatusCode.NotFound)
            {
                var message=L.T("El canal de actualizaciones no está disponible. No se ha podido verificar si hay una nueva versión.");
                StatusText.Text=message;
                if(manual)UpdateNotice(message);
                return;
            }
            if(manifest is null){if(manual){StatusText.Text=L.T("Ya tienes la última versión.");UpdateNotice(StatusText.Text+"  ·  "+running);}return;}
            StatusText.Text = L.T("Actualización disponible");
            var tag="v"+manifest.Version;
            var installed=InstallerHandoff.IsInstalled(AppContext.BaseDirectory,"Sealsworn.MarkdownLab");
            // Single-file apps keep the installed marker next to the executable.
            var panel=new StackPanel{Margin=new Thickness(20),Width=460};
            panel.Children.Add(new TextBlock{Text="MarkdownLab "+tag+L.T(" disponible"),FontSize=21,FontWeight=FontWeights.SemiBold});
            panel.Children.Add(new TextBlock { Text = L.T("Versión instalada") + "   " + running, Margin = new Thickness(0,4,0,16) });
            if (!string.IsNullOrWhiteSpace(manifest.Notes))
                panel.Children.Add(new TextBlock { Text = L.T("Novedades"), FontWeight = FontWeights.SemiBold });
            var notes=manifest.Notes;
            panel.Children.Add(new ScrollViewer{MaxHeight=220,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Content=new TextBlock{Text=notes,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,12,0,12)}});
            var buttons=new WrapPanel();panel.Children.Add(buttons);
            var download=new Button{Style=(Style)Resources["PrimaryAction"],Content=installed?L.T("Descargar instalador"):L.T("Abrir descarga portátil")};
            var later=new Button{Content=L.T("Ahora no"),IsCancel=true,IsDefault=true};
            buttons.Children.Add(download);buttons.Children.Add(later);
            var dialog=Dialog(L.T("Actualización disponible"),panel);
            download.Click+=(_,_)=>dialog.DialogResult=true;
            if(dialog.ShowDialog()!=true)return;
            if(!installed){Process.Start(new ProcessStartInfo(ReleasePage){UseShellExecute=true});return;}
            StatusText.Text=L.T("Descargando actualización…");
            var path = await DownloadWithProgressAsync(client, manifest, folder);
            if (path is null) { StatusText.Text = L.T("Actualización cancelada"); return; }
            StatusText.Text = L.T("Instalador verificado");
            if (RecoveryPrompt(StatusText.Text + ". " + L.T("MarkdownLab se cerrará para iniciar la instalación."),
                L.T("Instalar actualización"), title: L.T("Actualización disponible")) != 1) return;
            CaptureTab();
            if(documents.Any(d=>d.Dirty))
            {
                if(RecoveryPrompt(L.T("Guarda todos los documentos antes de instalar la actualización. ¿Guardar ahora?"), L.T("Guardar"), title:L.T("Instalar actualización"))!=1||!SaveAll()){StatusText.Text=L.T("Actualización cancelada");return;}
            }
            if(!ConfirmExit())return;
            try
            {
                using var session=UpdateSessionLock.Acquire(folder);
                var journal=new UpdateJournal(folder,"MarkdownLab");
                var recovery=new UpdateRecovery(journal);
                if(recovery.Assess(running).Status is not (RecoveryStatus.NoTransaction or RecoveryStatus.Healthy or RecoveryStatus.Aborted or RecoveryStatus.RolledBack))
                    throw new InvalidOperationException("Unresolved update transaction.");
                var store=new VerifiedPackageStore(Path.Combine(folder,"packages"),publicKey,"MarkdownLab","stable");
                await client.RetainDownloadedAsync(manifest,path,store);
                var transaction=journal.Begin(running.ToString(3),manifest.Version);
                journal.Advance(transaction.Id,UpdatePhase.HandoffStarted);
                StatusText.Text=L.T("Iniciando el instalador…");
                await InstallerHandoff.LaunchAsync(new PreparedUpdate(manifest,path),folder,applicationUpdateSwitch:"/MARKDOWNLABUPDATE",transactionId:transaction.Id);
                Application.Current.Shutdown();
            }
            catch {workspaceTimer.Start();throw;}
        }
        catch(Exception ex){if(manual)UpdateNotice(L.T("No se pudo actualizar: ").TrimEnd(' ', ':'), ex.Message);else StatusText.Text=L.T("No se pudo comprobar la actualización");}
        finally{checkingUpdate=false;}
    }
    private async Task<string?> DownloadWithProgressAsync(UpdateClient client, UpdateManifest manifest, string folder)
    {
        using var cancellation = new CancellationTokenSource();
        var panel = new StackPanel { Margin = new Thickness(24), Width = 420 };
        var label = new TextBlock { Text = "MarkdownLab  " + manifest.Version, FontSize = 18, FontWeight = FontWeights.SemiBold };
        var bar = new ProgressBar { Maximum = 100, Height = 8, IsIndeterminate = true, Margin = new Thickness(0,12,0,12) };
        var percent = new TextBlock { Text = L.T("Descargando actualización…") };
        var cancel = new Button { Content = L.T("Cancelar descarga"), HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(label);
        panel.Children.Add(bar);
        panel.Children.Add(percent);
        panel.Children.Add(cancel);
        var dialog = Dialog(L.T("Descargar instalador"), panel);
        cancel.Click += (_, _) => dialog.Close();
        bool finished = false;
        dialog.Closed += (_, _) => { if (!finished) cancellation.Cancel(); };
        var progress = new Progress<int>(value =>
        {
            bar.IsIndeterminate = false;
            bar.Value = value;
            percent.Text = L.T("Descargando actualización…") + "  " + value + "%";
        });
        var task = client.DownloadAsync(manifest, folder, progress, cancellation.Token);
        dialog.ContentRendered += async (_, _) =>
        {
            try { await task; }
            catch (Exception) { /* El llamador recibe el error al esperar la misma tarea. */ }
            finally { finished = true; if (dialog.IsVisible) dialog.Close(); }
        };
        dialog.ShowDialog();
        try { var path = await task; return cancellation.IsCancellationRequested ? null : path; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return null; }
    }

    private async Task HandleRecoveryAsync(RecoveryAssessment assessment,UpdateRecovery recovery,VerifiedPackageStore store,Version running,string folder)
    {
        if(assessment.Transaction is not { } t){UpdateNotice(L.T("Registro de actualización no válido. Consulta la documentación de recuperación."));return;}
        var versions = $"{t.PreviousVersion}  →  {t.TargetVersion}";
        if(assessment.Status==RecoveryStatus.Interrupted && t.Phase==UpdatePhase.Prepared)
        {
            if(RecoveryPrompt(versions + "\n\n" + L.T("¿Cancelar la actualización preparada?"), L.T("Cancelar actualización"))==1)
                recovery.CancelPrepared(t.Id,running);
            return;
        }
        if(assessment.Status==RecoveryStatus.Interrupted && t.Phase is (UpdatePhase.HandoffStarted or UpdatePhase.AwaitingHealthCheck)
            && !new InstallerExitEvidence(folder).HasCompletion(t.Id))
        {
            if(RecoveryPrompt(versions + "\n\n" + L.T("La última actualización no se ha completado. Puedes seguir usando tu versión actual si cancelaste antes de que se copiaran archivos, cerraste el instalador y comprobaste que puedes abrir, editar y guardar documentos. Si no estás seguro, pulsa Más tarde y consulta la ayuda."), L.T("Continuar con mi versión"), attest:true)!=1)return;
            var processes=Process.GetProcesses();
            try
            {
                if(processes.Any(p=>p.ProcessName.Contains("-win-x64-setup",StringComparison.OrdinalIgnoreCase) ||
                    p.ProcessName.Contains("MarkdownLab-Setup",StringComparison.OrdinalIgnoreCase)))
                {
                    UpdateNotice(L.T("Cierra todos los instaladores antes de resolver la interrupción."));
                    return;
                }
            }
            finally {foreach(var p in processes)p.Dispose();}
            if(new InstallerExitEvidence(folder).HasCompletion(t.Id))
            {
                UpdateNotice(L.T("Actualización interrumpida. No borres el registro. Consulta la documentación de recuperación manual."));
                return;
            }
            recovery.ResolveInterrupted(t.Id,running,true,true,true);
            return;
        }
        if(!new InstallerExitEvidence(folder).HasCompletion(t.Id))
        {
            UpdateNotice(L.T("No hay justificante de instalación completada. Se requiere recuperación manual."));
            return;
        }
        if(assessment.Status is RecoveryStatus.HealthCheckRequired or RecoveryStatus.RollbackHealthCheckRequired)
        {
            var choice=RecoveryPrompt(versions + "\n\n" + L.T("¿Ha terminado el instalador y has comprobado que puedes abrir, editar y guardar un documento de prueba?"), L.T("Confirmar funcionamiento"), assessment.Status==RecoveryStatus.HealthCheckRequired ? L.T("Restaurar versión anterior") : null, attest:true);
            if(choice==1)
            {
                if(assessment.Status==RecoveryStatus.HealthCheckRequired) recovery.ConfirmHealthy(t.Id,running);
                else recovery.ConfirmRollbackHealthy(t.Id,running);
                return;
            }
            if(choice!=2 || assessment.Status==RecoveryStatus.RollbackHealthCheckRequired)return;
        }
        if(assessment.Status is RecoveryStatus.HealthCheckRequired or RecoveryStatus.RecoveryRequired or RecoveryStatus.RollbackInterrupted)
        {
            if(RecoveryPrompt(versions + "\n\n" + L.T("¿Restaurar la versión anterior? Confirma que el instalador ha terminado, que tienes copias de seguridad y que tus datos son compatibles con la versión anterior. Se requiere un instalador firmado conservado."), L.T("Restaurar versión anterior"), attest:true)!=1)return;
            CaptureTab();
            if(documents.Any(d=>d.Dirty)&&!SaveAll())return;
            if(!ConfirmExit())return;
            try
            {
                recovery.RequireRecovery(t.Id);
                var update=await new RollbackManager(recovery,store).PrepareAsync(t.Id,running,true,true,folder);
                recovery.MarkRollbackStarted(t.Id,running);
                await InstallerHandoff.LaunchAsync(update,folder,applicationUpdateSwitch:"/MARKDOWNLABUPDATE",transactionId:t.Id);
                Application.Current.Shutdown();
            }
            catch {workspaceTimer.Start();throw;}
            return;
        }
        UpdateNotice(L.T("Actualización interrumpida. No borres el registro. Consulta la documentación de recuperación manual."));
    }

    private int RecoveryPrompt(string message, string primary, string? alternative=null, string? title=null, bool attest=false)
    {
        int result=0;
        var panel=new StackPanel{Margin=new Thickness(20),Width=480};
        panel.Children.Add(new TextBlock{Text=message,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,18)});
        var confirmation = new CheckBox { Content = L.T("Confirmo que se cumplen estas condiciones"), Margin = new Thickness(0,0,0,16) };
        if (attest) panel.Children.Add(confirmation);
        var buttons=new WrapPanel();
        panel.Children.Add(buttons);
        var dialog=CreateThemedDialog(title ?? L.T("Recuperación de actualizaciones"),panel);
        void Add(string label,int value)
        {
            var button=new Button{Content=label,Margin=new Thickness(0,0,8,4),Padding=new Thickness(10,6,10,6)};
            if (value == 1) button.Style = (Style)Resources["PrimaryAction"];
            if (value == 1 && attest)
                button.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("IsChecked") { Source = confirmation });
            button.IsDefault = value == 0;
            button.Click+=(_,_)=>{result=value;dialog.DialogResult=true;};
            buttons.Children.Add(button);
        }
        Add(L.T("Más tarde"),0);
        if(alternative is not null)Add(alternative,2);
        Add(primary,1);
        dialog.ShowDialog();
        return result;
    }

    private void UpdateNotice(string message, string? detail = null)
    {
        var panel=new StackPanel{Margin=new Thickness(20),Width=380};
        panel.Children.Add(new TextBlock{Text=message,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,12)});
        if (detail is not null)
            panel.Children.Add(new Expander { Header = L.T("Detalles técnicos"), Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap } });
        var close=new Button{Content=L.T("Aceptar"),IsCancel=true,IsDefault=true};panel.Children.Add(close);
        Dialog(L.T("Actualizaciones"),panel).ShowDialog();
    }
}
