using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
namespace IpaDesktop.Tests;

[Collection("Desktop UI")]
public sealed class UiTests(DesktopUiSession session)
{
 static T Find<T>(Window window,string name) where T:Control => window.FindControl<T>(name) ?? window.GetLogicalDescendants().OfType<T>().First(x=>x.Name==name);
 static void Click(Window window,string name)
 {
  var button=Find<Button>(window,name);
  if(button.Command != null) button.Command.Execute(button.CommandParameter);
  else button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
 }
 static Task ClickAsync(Window window,string name)
 {
  var button=Find<Button>(window,name);
  return Assert.IsType<OperationCommand>(button.Command).ExecuteAsync(button.CommandParameter);
 }
 static async Task Wait(Func<bool> condition)
 {
  var time=Stopwatch.StartNew();
  while(!condition()){if(time.Elapsed.TotalSeconds>8)throw new TimeoutException("UI did not reach expected state");await Task.Delay(15);}
 }
 static Engine Backend(string root,RecordingProcessRunner runner=null)
 {
  var engine=new Engine(root,runner??new RecordingProcessRunner(),new InstalledAppleSupportProbe());
  engine.Settings.Current="test"; engine.Settings.CheckGuiUpdates=false;engine.Settings.AutoUpdate=false;engine.Settings.AutoUpdateDeviceTools=false;engine.Settings.SoundsEnabled=false;
  var bins=Path.Combine(root,"Versions/test/"+RuntimePlatform.ToolFolder);Directory.CreateDirectory(bins);
  foreach(var name in new[]{"ipatool.exe","idevice_id.exe","ideviceinfo.exe","ideviceinstaller.exe","idevicepair.exe"})File.WriteAllText(Path.Combine(bins,RuntimePlatform.ToolName(name)),"fixture");
  return engine;
 }
 static bool Busy(Desktop desktop)=>desktop.Model.IsBusy;
    sealed class AvailableGuiUpdate : IGuiUpdates
    {
        public string LaunchedStage { get; private set; }

        public Task<Release> Check(CancellationToken cancellation) =>
            Task.FromResult(new Release { tag_name = "v99.0.0" });

        public Task<string> Prepare(Release release, CancellationToken cancellation, Action<double> progress)
        {
            Assert.Equal("v99.0.0", release.tag_name);
            progress(100);
            return Task.FromResult("verified-stage");
        }

        public void Launch(string stage) => LaunchedStage = stage;
    }

    [Fact]
    public Task ConfirmingUpdateFromSettingsLaunchesThePreparedPackageAndClosesTheApp() => session.Run(async () =>
    {
        using var folder = new TempFolder();
        var updates = new AvailableGuiUpdate();
        var window = new MainWindow();
        using var interaction = new AvaloniaDesktopInteraction(window);
        var services = Backend(folder.Path).CreateDesktopServices() with { GuiUpdates = updates };
        using var model = new DesktopViewModel(services, interaction);
        window.DataContext = model;
        interaction.BindMenus(model);
        window.Show();

        try
        {
            Find<TabItem>(window, "SettingsTab").IsSelected = true;
            await model.Updates.CheckGui(default);
            var installation = ClickAsync(window, "InstallGuiUpdate");
            await Wait(() => window.OwnedWindows.Any());
            var confirmation = Assert.IsType<ConfirmationViewModel>(window.OwnedWindows.Single().DataContext);
            confirmation.AcceptCommand.Execute(null);
            await installation;
            await Wait(() => !window.IsVisible);

            Assert.Equal("verified-stage", updates.LaunchedStage);
        }
        finally
        {
            await model.ShutdownAsync();
            window.Close();
        }
    });

    sealed class HeldNetwork : INetworkDiagnostics
    {
        public readonly TaskCompletionSource Cleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token;
        public async Task<string> DiagnoseAsync(CancellationToken cancellation)
        {
            Token = cancellation;
            try { await Task.Delay(Timeout.Infinite, cancellation); return "unreachable"; }
            finally { Cleanup.TrySetResult(); await Release.Task; }
        }
    }
    [Fact]
    public Task ClosingMainWindowCancelsChildProbeAndWaitsForItsCleanup() => session.Run(async () =>
    {
        using var folder = new TempFolder(); var network = new HeldNetwork();
        var window = new MainWindow(); var interaction = new AvaloniaDesktopInteraction(window);
        var services = Backend(folder.Path).CreateDesktopServices() with { Network = network };
        var model = new DesktopViewModel(services, interaction); window.DataContext = model; interaction.BindMenus(model);
        window.Closing += (_, e) => { if (!model.RequestClose()) e.Cancel = true; };
        window.Closed += (_, _) => { model.Dispose(); interaction.Dispose(); }; window.Show();
        try
        {
            var dialogCommand = model.Library.NetworkSettingsCommand.ExecuteAsync();
            await Wait(() => window.OwnedWindows.OfType<NetworkSettingsWindow>().Any());
            var dialog = window.OwnedWindows.OfType<NetworkSettingsWindow>().Single();
            var settings = Assert.IsType<NetworkSettingsViewModel>(dialog.DataContext);
            var probe = settings.TestCommand.ExecuteAsync(); await Wait(() => network.Token.CanBeCanceled);
            window.Close(); await Wait(() => network.Cleanup.Task.IsCompleted);
            Assert.True(model.IsClosing); Assert.True(window.IsVisible); Assert.True(network.Token.IsCancellationRequested);
            Assert.False(model.Tasks.Completion.IsCompleted);
            network.Release.SetResult(); await Wait(() => !window.IsVisible); await probe; await dialogCommand;
            Assert.Equal(0, model.Tasks.PendingCount);
        }
        finally { network.Release.TrySetResult(); await model.ShutdownAsync(); window.Close(); }
    });
 static async Task AssertNavigationAtFractionalScales(Window window, TabControl tabs)
 {
  var content = (Control)window.Content;
  window.Content = null;
  var scaled = new LayoutTransformControl { Child = content };
  window.Content = scaled;
  foreach(var scale in new[]{1.0,1.25,1.5,2.0})
  {
   scaled.LayoutTransform=new ScaleTransform(scale,scale);window.Width=940*scale;window.Height=720*scale;
   foreach(var tab in tabs.Items.Cast<TabItem>())
   {
    tab.IsSelected=true;await Task.Delay(20);
    var label=tab.GetVisualDescendants().OfType<IconLabel>().Single();
    var indicator=tab.GetVisualDescendants().OfType<Border>().Single(x=>x.Name=="PART_SelectedPipe");
    var labelOrigin=label.TranslatePoint(default,tab).Value;
    var lineOrigin=indicator.TranslatePoint(default,tab).Value;
    Assert.True(labelOrigin.Y+label.Bounds.Height<=lineOrigin.Y-4,$"Header overlaps underline: {tab.Name}, scale {scale}");
    var count=label.GetVisualDescendants().OfType<TextBlock>().Single(x=>x.Name=="PART_Count");
    if(label.HasCount)
    {
     Assert.Equal("1234",count.Text);
     var badge=(Border)count.Parent;var badgeOrigin=badge.TranslatePoint(default,tab).Value;
     Assert.True(badgeOrigin.Y+badge.Bounds.Height<=lineOrigin.Y-4,"Badge overlaps underline");
     Assert.True(count.Bounds.Width>=count.DesiredSize.Width,"Counter truncated");
    }
    var origin=tab.TranslatePoint(default,window).Value;
    Assert.True(origin.X+tab.Bounds.Width*scale<=window.ClientSize.Width+1,"Navigation clipped");
   }
   var snapshots=Environment.GetEnvironmentVariable("IPA_UI_SNAPSHOTS");
   if(!String.IsNullOrEmpty(snapshots))
   {
    tabs.SelectedIndex=2;await Task.Delay(20);
    Directory.CreateDirectory(snapshots);using var frame=window.CaptureRenderedFrame();
    frame.Save(Path.Combine(snapshots,$"navigation-{scale:0.00}.png"),Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
   }
  }
 }

 [Fact] public Task QueueSetsAndNavigationRemainUsableAtMinimumSizeAndFractionalScales() => session.Run(async () =>
 {
  using var folder=new TempFolder();var backend=Backend(folder.Path);var desktop=new Desktop(backend,false);var window=desktop.Window;window.Show();
  try
  {
   Assert.IsType<MainWindow>(window);
   Assert.Equal("IPA Desktop · "+AppInfo.Version,window.Title);
   Assert.Equal(AppInfo.Version,Find<TextBlock>(window,"GuiVersionBadge").Text);
   Find<TextBox>(window,"Query").Text="123";Click(window,"Search");await Wait(()=>!Busy(desktop));Click(window,"AddChosen");
   Find<TextBox>(window,"Query").Text="456";Click(window,"Search");await Wait(()=>!Busy(desktop));Click(window,"AddChosen");
   Assert.Equal(2,Find<ItemsControl>(window,"ChosenApps").ItemCount);
   Find<TextBox>(window,"SetName").Text="Тестовый набор";Click(window,"SaveSet");
   Assert.Equal(2,backend.AppSets.Load().Single().Apps.Length);
   Click(window,"ClearChosen");Click(window,"UseSet");await Wait(()=>!Busy(desktop));
   Assert.Equal(2,Find<ItemsControl>(window,"ChosenApps").ItemCount);
   await Task.Delay(50);
   var toolbar=Find<ComboBox>(window,"VersionList");
   foreach(var name in new[]{"Versions","MoreSearch","AddChosen"})
   {
    var button=Find<Button>(window,name);
    Assert.Equal(toolbar.Bounds.Height,button.Bounds.Height);
    Assert.Equal(toolbar.Bounds.Y,button.Bounds.Y);
   }
   var download=Find<Button>(window,"Download");
   Assert.True(download.IsEffectivelyVisible);
   Assert.Equal(toolbar.Bounds.Height, download.Bounds.Height);
   Assert.Equal("Скачать (2)",download.Content);
   Assert.Contains(download.GetVisualDescendants().OfType<TextBlock>(),x=>x.Text=="Скачать (2)");
   Assert.Contains(download.GetVisualDescendants().OfType<AppIcon>(),x=>x.Kind==IconKind.Download);
   var tabs=window.GetLogicalDescendants().OfType<TabControl>().Single();
   window.Width=940;window.Height=720;tabs.SelectedIndex=1;await Task.Delay(50);
   desktop.Model.Device.Select("fixture",false,true);
   desktop.Model.Device.ShowSnapshot("fixture",new DeviceSnapshot("iPhone16,2","18.0",50UL*1073741824,"Служба установки отвечает"));
   await Task.Delay(30);
   var phoneSummary=Find<TextBlock>(window,"PhoneSummary");
   Assert.Contains("iPhone16,2",phoneSummary.Text);Assert.True(phoneSummary.IsEffectivelyVisible);
   Assert.True(phoneSummary.TranslatePoint(default,window).Value.X+phoneSummary.Bounds.Width<=window.ClientSize.Width,"Phone card clipped");
   Assert.True(Find<DataGrid>(window,"Files").Bounds.Height>=80,"Files table collapsed: " + Find<DataGrid>(window,"Files").Bounds.Height);
   Assert.NotNull(Find<TextBlock>(window,"DeviceDetectionStatus"));
   foreach(var tab in tabs.Items.Cast<TabItem>())
   {
    var origin=tab.TranslatePoint(default,window);
    Assert.NotNull(origin);
    Assert.True(origin.Value.X>=0 && origin.Value.X+tab.Bounds.Width<=window.ClientSize.Width,"Tab header clipped: "+tab.Header);
   }
   foreach(var name in new[]{"AddInstall","InstallFiles","DeleteFiles","DeviceApps","CheckConnection"})
   {
    var button=Find<Button>(window,name);var origin=button.TranslatePoint(default,window);
    if(name is "AddInstall" or "InstallFiles" or "DeleteFiles")
    {
     var install=Find<Button>(window,"InstallFiles");
     Assert.Equal(install.TranslatePoint(default,window).Value.Y,button.TranslatePoint(default,window).Value.Y);
     Assert.Equal(install.Bounds.Height,button.Bounds.Height);
    }
    Assert.True(button.IsEffectivelyVisible,"Frequent action hidden: "+name);
    Assert.True(origin.Value.X>=0 && origin.Value.X+button.Bounds.Width<=window.ClientSize.Width,"Action clipped: "+name);
   }
   desktop.Model.Queue.Start("Скачивание",Enumerable.Range(1,1234).Select(i=>new QueueSeed(i+"@latest","App "+i,"Последняя")),null,"Fixture",_=>{});
   await Task.Delay(50);
   var count=Find<TabItem>(window,"QueueTab").GetVisualDescendants().OfType<TextBlock>().Single(x=>x.Name=="PART_Count");
   Assert.Equal("1234",count.Text);
   var queueTab=Find<TabItem>(window,"QueueTab");var countOrigin=count.TranslatePoint(default,queueTab).Value;
   Assert.True(countOrigin.X>=0&&countOrigin.X+count.Bounds.Width<=queueTab.Bounds.Width,"Queue count clipped");
   Assert.True(count.Bounds.Width>=count.DesiredSize.Width,"Queue count width truncated");
   foreach(var tab in tabs.Items.Cast<TabItem>())
   {
    var origin=tab.TranslatePoint(default,window).Value;
    Assert.True(origin.X+tab.Bounds.Width<=window.ClientSize.Width,"Tab clipped after count update");
   }
   await AssertNavigationAtFractionalScales(window, tabs);
   desktop.Model.Queue.Begin(1);desktop.Model.Queue.Result(null);await Task.Delay(30);
   var queueHeader = Find<TabItem>(window, "QueueTab");
   Assert.Equal("1233", queueHeader.GetVisualDescendants().OfType<IconLabel>().Single().Count);
   Assert.Equal("1233", queueHeader.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "PART_Count").Text);
  }
  finally{window.Close();}
 });
 [Fact] public Task JournalReopensWithHistoryAndMoreMenuKeepsActionsAvailable() => session.Run(async () =>
 {
  using var folder=new TempFolder();var desktop=new Desktop(Backend(folder.Path),false);var window=desktop.Window;window.Show();
  try
  {
   Assert.DoesNotContain(window.GetLogicalDescendants().OfType<TabItem>(),x=>Equals(x.Header,"Журнал"));
   desktop.Model.AppendJournal("before-open\n");Click(window,"ShowJournal");await Task.Delay(50);
   var journal=Assert.IsType<JournalWindow>(window.OwnedWindows.Single());
   Assert.Contains("before-open",journal.FindControl<TextBox>("JournalText").Text);
   desktop.Model.AppendJournal("while-open\n");await Task.Delay(30);
   Assert.Contains("while-open",journal.FindControl<TextBox>("JournalText").Text);journal.Close();
   desktop.Model.AppendJournal("while-closed\n");Click(window,"ShowJournal");await Task.Delay(30);
   journal=Assert.IsType<JournalWindow>(window.OwnedWindows.Single());Assert.Contains("while-closed",journal.FindControl<TextBox>("JournalText").Text);journal.Close();
   var more=Find<Button>(window,"MoreAccount");more.Flyout.ShowAt(more);await Task.Delay(30);
   Assert.True(Find<Button>(window,"AccountInfo").IsEffectivelyVisible);Click(window,"AccountInfo");await Wait(()=>!Busy(desktop));
   Assert.Contains("test@example.com",Find<TextBlock>(window,"AccountLabel").Text);
   Click(window,"CheckAppleSupport");await Wait(()=>!Busy(desktop));
   Assert.Equal("Служба Apple запущена",desktop.Model.Device.SupportMessage);
   Find<TabItem>(window,"FilesTab").IsSelected=true;var deviceMore=Find<Button>(window,"MoreDevice");deviceMore.Flyout.ShowAt(deviceMore);await Task.Delay(30);
   Assert.Equal(desktop.Model.Device.SupportMessage,Find<TextBlock>(window,"AppleSupportStatus").Text);deviceMore.Flyout.Hide();
  }
  finally{window.Close();}
 });
 [Fact] public Task RestartedDownloadQueueWaitsForOriginalAccountAndRestoresItsResumeAction() => session.Run(async () =>
 {
  using var folder=new TempFolder();var runner=new RecordingProcessRunner();var engine=Backend(folder.Path,runner);
  var first=new Desktop(engine,false);first.Window.Show();await ClickAsync(first.Window,"AccountInfo");
  first.Model.Queue.Start("Скачивание",new[]{new QueueSeed("123@latest","Restored app","Последняя")},null,"Account",_=>throw new Exception("Old callback must not survive"),accountKey:first.Model.AccountKey);
  first.Model.Queue.Begin(1);
  first.Window.Close();
  await Wait(() => !first.Window.IsVisible);
  var second=new Desktop(engine,false);var window=second.Window;window.Show();
  try
  {
   Assert.Equal(QueueItemState.Interrupted,Assert.Single(second.Model.Queue.Items).State);Assert.False(second.Model.Queue.ResumeCommand.CanExecute(null));
   runner.SessionEmail="other@example.com";await ClickAsync(window,"AccountInfo");Assert.False(second.Model.Queue.ResumeCommand.CanExecute(null));
   runner.SessionEmail="test@example.com";await ClickAsync(window,"AccountInfo");Assert.True(second.Model.Queue.ResumeCommand.CanExecute(null));
   second.Model.Queue.ResumeCommand.Execute(null);await Wait(()=>!Busy(second));Assert.Equal(QueueItemState.Succeeded,second.Model.Queue.Items.Single().State);
   Assert.Contains(runner.Calls,x=>x.Length>0&&x[0]=="download");
  }
  finally{window.Close();}
 });
 [Fact]
 public Task ExpiredSessionPausesDownloadsAndResumesFromTheFailedIpa() => session.Run(async () =>
 {
  using var folder = new TempFolder();
  var runner = new RecordingProcessRunner
  {
   DownloadFailure = args => args.Contains("456") ? "Error: session expired. Please log in again." : null
  };
  var engine = Backend(folder.Path, runner);
  var desktop = new Desktop(engine, false); var window = desktop.Window; window.Show();
  try
  {
   await ClickAsync(window, "AccountInfo");
   desktop.Model.Search.StartDownloads(new List<DownloadItem>
   {
    new() { ID = "123", Name = "Already downloaded" },
    new() { ID = "456", Name = "Interrupted download" },
    new() { ID = "789", Name = "Waiting download" }
   });
   await Wait(() => !Busy(desktop));
   var items = desktop.Model.Queue.Items;
   Assert.Equal(new[] { QueueItemState.Succeeded, QueueItemState.Failed, QueueItemState.Paused }, items.Select(row => row.State));
   Assert.True(Find<Button>(window, "Login").IsEnabled);
   Assert.False(desktop.Model.Queue.ResumeCommand.CanExecute(null));
   await ClickAsync(window, "AccountInfo");
   Assert.False(desktop.Model.Queue.ResumeCommand.CanExecute(null));

   using (engine.AccountRequests.Enter(true, TestContext.Current.CancellationToken))
    engine.AccountRequests.LoginSucceeded();
   runner.SessionEmail = "other@example.com";
   await ClickAsync(window, "AccountInfo");
   Assert.False(desktop.Model.Queue.ResumeCommand.CanExecute(null));
   runner.SessionEmail = "test@example.com";
   runner.DownloadFailure = null;
   await ClickAsync(window, "AccountInfo");
   Assert.True(desktop.Model.Queue.ResumeCommand.CanExecute(null));
   desktop.Model.Queue.ResumeCommand.Execute(null);
   await Wait(() => !Busy(desktop));
   Assert.All(items, row => Assert.Equal(QueueItemState.Succeeded, row.State));
   var downloads = runner.Calls.Where(args => args.Length > 0 && args[0] == "download");
   Assert.Equal(new[] { "123", "456", "456", "789" }, downloads.Select(args => args[Array.IndexOf(args, "-i") + 1]));
  }
  finally { window.Close(); }
 });
 static void AddAccountMetadata(LocalRow row, int id = 123)
 {
  using var zip=System.IO.Compression.ZipFile.Open(row.Path,System.IO.Compression.ZipArchiveMode.Update);
  using var writer=new StreamWriter(zip.CreateEntry("iTunesMetadata.plist").Open());
  writer.Write($"<plist><dict><key>itemId</key><integer>{id}</integer><key>appleId</key><string>fixture@example.com</string><key>softwareVersionBundleId</key><string>com.fixture</string><key>bundleShortVersionString</key><string>1.0</string></dict></plist>");
 }
 [Fact] public Task DeviceLibraryAndResultVerificationRequireExplicitConfirmation() => session.Run(async () =>
 {
  using var fixture=new PairingFixture();var row=fixture.Ipa("Library");AddAccountMetadata(row);
  fixture.Runner.InventoryXml="<plist><array><dict><key>CFBundleIdentifier</key><string>com.fixture</string><key>CFBundleDisplayName</key><string>Library fixture</string><key>CFBundleShortVersionString</key><string>1.0</string><key>iTunesMetadata</key><dict><key>itemId</key><integer>123</integer></dict></dict></array></plist>";
  var desktop=new Desktop(fixture.Engine,false);var window=desktop.Window;window.Show();
  try
  {
   var phones=Find<ComboBox>(window,"DeviceList");phones.ItemsSource=new[]{fixture.Device};phones.SelectedIndex=0;
   Click(window,"CheckConnection");await Wait(()=>!Busy(desktop));
   Click(window,"DeviceApps");await Wait(()=>!Busy(desktop));
   var browser=Assert.IsType<AppBrowserWindow>(window.OwnedWindows.Single());Assert.Single(browser.Apps.ItemsSource.Cast<LibraryApp>());browser.Close();
   var file=new FileInfo(row.Path);desktop.Model.Queue.Start("Установка",new[]{new QueueSeed(row.Path,"Library","1.0"){FileSize=file.Length,ModifiedTicks=file.LastWriteTimeUtc.Ticks}},fixture.Device.ID+"|False","Phone",_=>{});
   desktop.Model.Queue.Begin(1);desktop.Model.Queue.Stop("Обрыв",false);Assert.True(desktop.Model.Queue.VerifyCommand.CanExecute(null));desktop.Model.Queue.VerifyCommand.Execute(null);
   await Wait(()=>window.OwnedWindows.Any(x=>x.Title=="Версия найдена на iPhone"));Assert.Equal(QueueItemState.Uncertain,desktop.Model.Queue.Items.Single().State);
   var confirm=window.OwnedWindows.Single(x=>x.Title=="Версия найдена на iPhone");confirm.GetLogicalDescendants().OfType<Button>().Single(x=>Equals(x.Content,"Продолжить")).Command.Execute(null);
   await Wait(()=>!Busy(desktop));Assert.Equal(QueueItemState.Succeeded,desktop.Model.Queue.Items.Single().State);
  }
  finally{window.Close();}
 });
 [Fact] public Task SetWizardReusesOnlyMatchingLocalIpaAndConfirmsBeforeInstalling() => session.Run(async () =>
 {
  using var fixture=new PairingFixture();var row=fixture.Ipa("Set");AddAccountMetadata(row);
  var binaries=Path.Combine(fixture.Engine.Root,"Versions/fixture/"+RuntimePlatform.ToolFolder);File.WriteAllText(Path.Combine(binaries,RuntimePlatform.ToolName("ipatool.exe")),"fixture");
  var remote = fixture.Ipa("Remote", "<key>CFBundleIdentifier</key><string>com.fixture</string>");
  AddAccountMetadata(remote, 456);
  fixture.Runner.PreparedIpa=Path.Combine(fixture.Engine.Root,"download-fixture.ipa");File.Move(remote.Path,fixture.Runner.PreparedIpa);
  fixture.Engine.AppSets.AddApps("Local set",new[]{new AppRow{ID="123",Name="Set"},new AppRow{ID="456",Name="Remote"}});
  var desktop=new Desktop(fixture.Engine,false);var window=desktop.Window;window.Show();
  async Task Confirm(string title)
  {
   await Wait(()=>window.OwnedWindows.Any(x=>x.Title==title));var dialog=window.OwnedWindows.Single(x=>x.Title==title);
   dialog.GetLogicalDescendants().OfType<Button>().Single(x=>Equals(x.Content,"Продолжить")).Command.Execute(null);
  }
  try
  {
   Find<TabItem>(window,"FilesTab").IsSelected=true;
   var phones=Find<ComboBox>(window,"DeviceList");phones.ItemsSource=new[]{fixture.Device};phones.SelectedIndex=0;
   Click(window,"InstallSet");await Confirm("Подготовка установки набора");await Wait(()=>window.OwnedWindows.Any(x=>x.Title=="Установка"));Assert.Equal(0,fixture.Runner.Installs);
   var confirmation=window.OwnedWindows.Single(x=>x.Title=="Установка");
   var text=String.Join(" ",confirmation.GetLogicalDescendants().OfType<TextBlock>().Select(x=>x.Text));
   Assert.Contains("fixture@example.com",text);Assert.Contains(fixture.Device.DisplayLabel,text);Assert.Contains("Готовый IPA найден",text);Assert.Contains("Собран из кэша",text);
   await Confirm("Установка");await Wait(()=>!Busy(desktop)&&fixture.Runner.Installs==2);
   Assert.Contains("из кэша: 1",desktop.Model.NoticeText);
   var installed=desktop.Model.Queue.Items.First(item=>item.Kind=="Установка");
   Assert.Equal(QueueItemState.Succeeded,installed.State);Assert.Equal(desktop.Model.AccountKey,installed.Batch.AccountKey);
   Click(window,"NextClient");await Confirm("Следующий клиент");
   await Wait(()=>desktop.Model.Status=="Готово к следующему клиенту");
   Assert.Null(desktop.Model.AccountKey);Assert.Empty(desktop.Model.Queue.VisibleItems);Assert.True(installed.Batch.Archived);
   Assert.Single(fixture.Engine.AppSets.Load());Assert.True(File.Exists(row.Path));
  }
  finally{window.Close();}
 });
 public static bool IsWindows => OperatingSystem.IsWindows();
 [Theory]
 [InlineData(false)]
 [InlineData(true)]
 public Task InstallationQueueRecoversSamePhoneAndSkipsCompletedIpa(bool matchingBuild) => session.Run(async () =>
 {
  using var fixture=new PairingFixture();var rows=new[]{fixture.Ipa("One"),fixture.Ipa("Second","<key>CFBundleIdentifier</key><string>com.fixture.two</string><key>CFBundleShortVersionString</key><string>1.0</string><key>CFBundleVersion</key><string>7</string>"),fixture.Ipa("Three")};
  fixture.Runner.DisconnectAt=2;var desktop=new Desktop(fixture.Engine,false);var window=desktop.Window;window.Show();
  async Task ConfirmInstall(int expectedInstalls)
  {
   await Wait(()=>window.OwnedWindows.Any(x=>x.Title=="Установка"));
   var dialog=window.OwnedWindows.Single(x=>x.Title=="Установка");
   bool started=false,finished=false;
   void Changed(object sender,System.ComponentModel.PropertyChangedEventArgs args)
   {
    if(args.PropertyName!=nameof(DesktopViewModel.IsBusy))return;
    if(desktop.Model.IsBusy)started=true;else if(started)finished=true;
   }
   desktop.Model.PropertyChanged+=Changed;
   try
   {
    dialog.GetLogicalDescendants().OfType<Button>().Single(x=>Equals(x.Content,"Продолжить")).Command.Execute(null);
    await Wait(()=>finished);
   }
   finally{desktop.Model.PropertyChanged-=Changed;}
   var diagnostic="installs="+fixture.Runner.Installs+" rows="+desktop.Model.Queue.Items.Count+" status="+desktop.Model.Status+"\n"+
    String.Join("\n",desktop.Model.Queue.Items.Select(x=>x.Name+": "+x.Status+" "+x.Detail))+"\n"+ToolTip.GetTip(Find<TextBlock>(window,"NoticeText"));
   Assert.True(fixture.Runner.Installs==expectedInstalls,diagnostic);
   Assert.True(desktop.Model.Queue.Items.Count==3,diagnostic);
  }
  try
  {
   Find<TabItem>(window,"FilesTab").IsSelected=true;
   Find<TabItem>(window,"FilesTab").IsSelected=true;await Task.Delay(20);
   var files=Find<DataGrid>(window,"Files");await Wait(()=>files.ItemsSource?.Cast<LocalRow>().Count()==3);
   var devices=Find<ComboBox>(window,"DeviceList");devices.ItemsSource=new[]{fixture.Device};devices.SelectedIndex=0;
   foreach(var row in files.ItemsSource.Cast<LocalRow>().ToArray())files.SelectedItems.Add(row);await Wait(()=>desktop.Model.Files.Files.SelectedItems.Count==3);Click(window,"AddInstall");
   Assert.Equal(3,Find<ItemsControl>(window,"ChosenFiles").ItemCount);
   Click(window,"InstallFiles");await ConfirmInstall(2);Assert.Equal(2,fixture.Runner.Installs);
   Assert.Equal(new[]{QueueItemState.Succeeded,QueueItemState.Uncertain,QueueItemState.Paused},desktop.Model.Queue.Items.Select(x=>x.State));
   Assert.Equal(PhoneStatus.Lost,desktop.Model.Device.Status);Assert.False(desktop.Model.Queue.ResumeCommand.CanExecute(null));
   Assert.False(Find<Button>(window,"NoticeRetry").IsEnabled);Assert.Contains("1 из 3 установлены",desktop.Model.NoticeText);
   if(matchingBuild) fixture.Runner.InventoryXml="<plist><array><dict><key>CFBundleIdentifier</key><string>com.fixture.two</string><key>CFBundleShortVersionString</key><string>1.0</string><key>CFBundleVersion</key><string>7</string></dict></array></plist>";
   fixture.Runner.DisconnectAt=0;await DesktopContract.ScanDevices(desktop);
   Assert.Equal(PhoneStatus.Ready,desktop.Model.Device.Status);Assert.True(desktop.Model.Queue.ResumeCommand.CanExecute(null));
   var original=(DeviceRow)devices.SelectedItem;
   devices.ItemsSource=new[]{new DeviceRow{ID="different",Name="Другой iPhone"}};devices.SelectedIndex=0;
   Assert.False(desktop.Model.Queue.ResumeCommand.CanExecute(null));
   devices.ItemsSource=new[]{original};devices.SelectedIndex=0;Assert.True(desktop.Model.Queue.ResumeCommand.CanExecute(null));
   Click(window,"NoticeRetry");await ConfirmInstall(matchingBuild?3:4);Assert.Contains("3 из 3 установлены",desktop.Model.NoticeText);
   Assert.All(desktop.Model.Queue.Items,x=>Assert.Equal(QueueItemState.Succeeded,x.State));
  }
  finally{window.Close();}
 });
 [Fact] public Task ConnectionFailureBlocksRetryUntilSelectedPhoneAnswersAgain() => session.Run(async () =>
 {
  using var fixture=new PairingFixture();var row=fixture.Ipa();var desktop=new Desktop(fixture.Engine,false);var window=desktop.Window;window.Show();
  try
  {
   var devices=Find<ComboBox>(window,"DeviceList");devices.ItemsSource=new[]{fixture.Device};devices.SelectedIndex=0;
   Find<TabItem>(window,"FilesTab").IsSelected=true;await Task.Delay(20);
   var files=Find<DataGrid>(window,"Files");files.ItemsSource=new[]{row};files.SelectedItem=row;await Wait(()=>desktop.Model.Files.Files.SelectedItems.Count==1);Click(window,"AddInstall");
   Assert.True(Find<Button>(window,"InstallFiles").IsEnabled);
   fixture.Runner.Pairing.Enqueue(("validate","No device found"));Click(window,"CheckConnection");await Wait(()=>!Busy(desktop));
   Assert.False(Find<Button>(window,"InstallFiles").IsEnabled);Assert.True(Find<Button>(window,"CheckConnection").IsEnabled);Assert.Equal(0,fixture.Runner.Installs);Assert.Equal(PhoneStatus.Lost,desktop.Model.Device.Status);
   Assert.True(Find<Border>(window,"ConnectionNotice").IsVisible);Assert.Contains("Соединение",Find<TextBlock>(window,"ConnectionTitle").Text);
   Assert.Contains("Что сделать",Find<TextBlock>(window,"NoticeRemedy").Text);
   await DesktopContract.ScanDevices(desktop);
   Assert.True(Find<Button>(window,"InstallFiles").IsEnabled);
   Assert.Contains("восстановлена",Find<TextBlock>(window,"ConnectionTitle").Text);Assert.Equal(PhoneStatus.Ready,desktop.Model.Device.Status);
   Click(window,"CheckConnection");await Wait(()=>!Busy(desktop));Assert.True(Find<Button>(window,"InstallFiles").IsEnabled, "title="+Find<TextBlock>(window,"ConnectionTitle").Text+" chosen="+Find<ItemsControl>(window,"ChosenFiles").ItemCount+" device="+devices.SelectedItem+" check="+Find<Button>(window,"CheckConnection").IsEnabled);
  }
  finally{window.Close();}
 });
 [Fact] public Task TrustRequestIsVisibleAndAutomaticallyCompletesAfterConfirmation() => session.Run(async () =>
 {
  using var fixture=new PairingFixture();fixture.Runner.WaitForTrust=true;var row=fixture.Ipa();var desktop=new Desktop(fixture.Engine,false);var window=desktop.Window;window.Show();
  try
  {
   var devices=Find<ComboBox>(window,"DeviceList");devices.ItemsSource=new[]{fixture.Device};devices.SelectedIndex=0;
   Click(window,"CheckConnection");await Wait(()=>Find<TextBlock>(window,"ConnectionTitle").Text?.Contains("Подтвердите")==true);
   Assert.True(Busy(desktop));Assert.Equal(PhoneStatus.WaitingForTrust,desktop.Model.Device.Status);Assert.True(Find<Button>(window,"Cancel").IsEnabled);Assert.Contains("Доверять",Find<TextBlock>(window,"ConnectionMessage").Text);
   window.Width=940;window.Height=720;await Task.Delay(50);
   fixture.Runner.Trusted=true;await Wait(()=>!Busy(desktop));Assert.Contains("готов",Find<TextBlock>(window,"ConnectionTitle").Text);Assert.Equal(0,fixture.Runner.Installs);
  }
  finally{window.Close();}
 });
 [Fact] public Task CanceledTrustWaitKeepsInstallationBlockedUntilConnectionIsChecked() => session.Run(async () =>
 {
  using var fixture=new PairingFixture();fixture.Runner.WaitForTrust=true;var row=fixture.Ipa();var desktop=new Desktop(fixture.Engine,false);var window=desktop.Window;window.Show();
  try
  {
   var devices=Find<ComboBox>(window,"DeviceList");devices.ItemsSource=new[]{fixture.Device};devices.SelectedIndex=0;
   Find<TabItem>(window,"FilesTab").IsSelected=true;await Task.Delay(20);
   var files=Find<DataGrid>(window,"Files");files.ItemsSource=new[]{row};files.SelectedItem=row;await Wait(()=>desktop.Model.Files.Files.SelectedItems.Count==1);Click(window,"AddInstall");
   Click(window,"CheckConnection");await Wait(()=>Find<TextBlock>(window,"ConnectionTitle").Text?.Contains("Подтвердите")==true);
   Click(window,"Cancel");await Wait(()=>!Busy(desktop));Assert.False(Find<Button>(window,"InstallFiles").IsEnabled);Assert.Contains("отменена",Find<TextBlock>(window,"ConnectionTitle").Text);
   Assert.Equal(0,fixture.Runner.Installs);fixture.Runner.Trusted=true;
   Click(window,"CheckConnection");await Wait(()=>!Busy(desktop));Assert.True(Find<Button>(window,"InstallFiles").IsEnabled, "title="+Find<TextBlock>(window,"ConnectionTitle").Text+" chosen="+Find<ItemsControl>(window,"ChosenFiles").ItemCount+" device="+devices.SelectedItem+" check="+Find<Button>(window,"CheckConnection").IsEnabled);
  }
  finally{window.Close();}
 });
 [Fact] public Task AutomaticDiscoveryPreservesIdentityAndStopsBeforeWork() => session.Run(async () =>
 {
  using var folder=new TempFolder();var runner=new RecordingProcessRunner{DeviceIds="00008030-0000111ABC000DEF"};var desktop=new Desktop(Backend(folder.Path,runner),false);var window=desktop.Window;window.Show();
  try
  {
   await DesktopContract.ScanDevices(desktop);var devices=Find<ComboBox>(window,"DeviceList");Assert.Equal(1,devices.ItemCount);Assert.NotNull(devices.SelectedItem);
   var original=devices.SelectedItem;await DesktopContract.ScanDevices(desktop);Assert.Same(original,devices.SelectedItem);
   runner.DeviceIds+="\n00008030-0000111ABC000ABC";await DesktopContract.ScanDevices(desktop);devices.SelectedIndex=1;var chosen=(DeviceRow)devices.SelectedItem;
   await DesktopContract.ScanDevices(desktop);Assert.Equal(chosen.ID,((DeviceRow)devices.SelectedItem).ID);
   runner.DeviceIds="00008030-0000111ABC000DEF";await DesktopContract.ScanDevices(desktop);Assert.Null(devices.SelectedItem);
   runner.DeviceIds="";await DesktopContract.ScanDevices(desktop);Assert.Equal(0,devices.ItemCount);Assert.False(Find<Button>(window,"InstallFiles").IsEnabled);
   runner.DeviceIds="00008030-0000111ABC000DEF";await DesktopContract.ScanDevices(desktop);Assert.NotNull(devices.SelectedItem);
   runner.FailDiscovery=true;await DesktopContract.ScanDevices(desktop);Assert.Equal(0,devices.ItemCount);runner.FailDiscovery=false;await DesktopContract.ScanDevices(desktop);Assert.Equal(1,devices.ItemCount);
   runner.HoldDiscovery=true;var scan=DesktopContract.ScanDevices(desktop);Assert.Same(scan,DesktopContract.ScanDevices(desktop));
   var pending=DesktopContract.BeginWait(desktop);await Wait(()=>scan.IsCompleted);Assert.True(runner.CanceledDiscoveries>0);pending.SetResult(true);await Wait(()=>!Busy(desktop));
   runner.HoldDiscovery=false;
  }
  finally{window.Close();}
 });
 [Fact] public Task ClosingWindowCancelsPendingDiscovery() => session.Run(async () =>
 {
  using var folder=new TempFolder();var runner=new RecordingProcessRunner{HoldDiscovery=true};var desktop=new Desktop(Backend(folder.Path,runner),false);var window=desktop.Window;window.Show();
  var scan=DesktopContract.ScanDevices(desktop);window.Close();await Wait(()=>!window.IsVisible);Assert.True(scan.IsCompleted);Assert.True(runner.CanceledDiscoveries>0);
 });
 [Fact] public Task LoginRetriesMasksClearsAndConfirmsTwoFactor() => session.Run(async () =>
 {
  using var folder=new TempFolder();var desktop=new Desktop(Backend(folder.Path),false);var owner=desktop.Window;owner.Show();
  try
  {
   var service=new WindowLoginService();using var login=new AppleLoginWindow(owner,service,CancellationToken.None);
   var result=login.Window.ShowDialog<bool>(owner);
   login.EmailBox.Text="fixture@example.com";login.PasswordBox.Text="Fixture-secret";
   var visibility = Find<Button>(login.Window, "AppleLoginPasswordVisibility");
   Assert.False(login.PasswordBox.RevealPassword);
   Assert.Equal("Показать пароль", visibility.Content);
   Click(login.Window, "AppleLoginPasswordVisibility");
   Assert.True(login.PasswordBox.RevealPassword);
   Assert.Equal("Скрыть пароль", visibility.Content);
   Assert.Equal("Fixture-secret", login.PasswordBox.Text);
   Click(login.Window, "AppleLoginPasswordVisibility");
   Assert.False(login.PasswordBox.RevealPassword);
   Click(login.Window, "AppleLoginPasswordVisibility");
   login.SubmitButton.Command.Execute(null);
   Assert.Equal("",login.PasswordBox.Text);Assert.NotEqual('\0',login.PasswordBox.PasswordChar);
   Assert.False(login.PasswordBox.RevealPassword);
   Assert.Equal("Показать пароль", visibility.Content);
   await login.Model.Attempt;await Wait(()=>login.Status.Text.ToLowerInvariant().Contains("повтор"));
   login.PasswordBox.Text="Fixture-secret";login.SubmitButton.Command.Execute(null);await Wait(()=>login.CodeBox.IsVisible&&login.SubmitButton.IsEnabled);
   Assert.False(visibility.IsEffectivelyVisible);
   Assert.False(login.CodeBox.RevealPassword);
   login.CodeBox.Text="12";login.SubmitButton.Command.Execute(null);await Wait(()=>login.Status.Text.Contains("шесть"));
   login.CodeBox.Text="123456";login.SubmitButton.Command.Execute(null);Assert.Equal("",login.CodeBox.Text);
   Assert.True(await result);Assert.Equal("fixture@example.com",login.SignedInEmail);Assert.Equal("",login.PasswordBox.Text);
  }
  finally{owner.Close();}
 });
 [Fact] public Task VersionMetadataDoesNotLoseMultiSelection() => session.Run(async () =>
 {
  using var folder=new TempFolder();var owner=new Desktop(Backend(folder.Path),false).Window;owner.Show();
  try
  {
   var service=new AppVersions(new VersionTool());var rows=await service.ListAsync("123",CancellationToken.None);
   using var dialog=new AppVersionWindow(owner,"Fixture","123",rows,service,CancellationToken.None);var result=dialog.Window.ShowDialog<bool>(owner);
   var grid=dialog.Window.GetLogicalDescendants().OfType<DataGrid>().Single();grid.SelectedItems.Add(rows[0]);grid.SelectedItems.Add(rows[1]);
   var details=dialog.Window.GetLogicalDescendants().OfType<Button>().Single(x=>Equals(x.Content,"Получить сведения"));details.Command.Execute(null);
   await Wait(()=>details.IsEnabled);Assert.Equal(2,grid.SelectedItems.Count);Assert.Equal("2.0",rows[0].Version);
   Assert.Equal("2026-11-24T11:22:30Z",rows[0].ReleaseDate);Assert.Equal("не указана",rows[1].ReleaseDate);
   dialog.Model.AddCommand.Execute(null);
   Assert.True(await result);Assert.Equal(2,dialog.SelectedIDs.Count);
  }
  finally{owner.Close();}
 });
}
