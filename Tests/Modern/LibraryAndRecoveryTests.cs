using System.Text;
using Xunit;
namespace IpaDesktop.Tests;

public sealed class LibraryAndRecoveryTests
{
 [Fact] public void InventoryReadsMetadataAndPlaceholdersAndNeverConfirmsIncompleteOrUnknownApps()
 {
  var metadata=Convert.ToBase64String(Encoding.UTF8.GetBytes("<plist><dict><key>itemId</key><integer>123</integer></dict></plist>"));
  var rows=DeviceApplications.Parse("note\n<plist><array><dict><key>CFBundleIdentifier</key><string>com.fixture</string><key>CFBundleShortVersionString</key><string>1.2</string><key>CFBundleVersion</key><string>7</string><key>IsPlaceholder</key><true/><key>iTunesMetadata</key><data>"+metadata+"</data></dict></array></plist>");
  var row=Assert.Single(rows);Assert.Equal("123",row.ID);Assert.True(row.Placeholder);
  var expected=new IpaDetails{BundleID=row.BundleID,Version="1.2",Build="7"};Assert.NotNull(DeviceApplications.Compare(expected,row));
  row.Placeholder=false;Assert.Null(DeviceApplications.Compare(expected,row));
  row.Build="8";Assert.NotNull(DeviceApplications.Compare(expected,row));
  Assert.NotNull(DeviceApplications.Compare(new IpaDetails(),row));
  Assert.ThrowsAny<Exception>(()=>DeviceApplications.Parse("not XML"));
 }
 [Fact] public void PurchasesKeepAppsAndHideOtherKnownPurchaseTypes()
 {
  var rows=PurchaseHistory.Parse("{\"apps\":[{\"id\":123,\"name\":\"App\",\"kind\":\"iOS App\",\"purchaseDate\":\"2026-01-01\"},{\"id\":124,\"name\":\"Book\",\"kind\":\"Book\"},{\"id\":125,\"name\":\"Video\",\"kind\":\"Video\"}]}");
  var row = Assert.Single(rows); Assert.Equal("123", row.ID); Assert.True(row.Downloadable);
 }
 [Fact] public void PastedAppStoreReferencesPreserveOrderAndRejectOtherHosts()
 {
  var rows = AppStoreReference.ParseList("id123, https://apps.apple.com/us/app/fixture/id456?mt=8\n123 789");
  Assert.Equal(new[] { "123", "456", "789" }, rows.Select(x => x.ID));
  Assert.Throws<ArgumentException>(() => AppStoreReference.ParseList("123 https://apps.apple.com.example.org/id456"));
  Assert.Throws<ArgumentException>(() => AppStoreReference.ParseList("123 --purchase"));
  var queue = new DownloadSelection();
  queue.AddVariant(rows[0], "200");
  Assert.Equal(2, queue.AddMissing(rows));
  Assert.Equal("200", queue.Snapshot()[0].VersionID);
 }

 [Fact] public async Task DownloadNamesUseArchiveMetadataAndKeepExistingCopies()
 {
  using var root = new TempFolder();
  var options = new State { IpaNameAppId = true };
  var downloads = new ApplicationDownloads(new NamingTool(), root.Path, nameSettings: () => options);
  var item = new DownloadItem { Name = "Search title", ID = "123" };
  var token = TestContext.Current.CancellationToken;
  var first = await downloads.DownloadFileAsync(item, token);
  var second = await downloads.DownloadFileAsync(item, token);
  Assert.Equal("Fixture App — 1.2 — iOS 17.0+ — 123.ipa", Path.GetFileName(first));
  Assert.Equal("Fixture App — 1.2 — iOS 17.0+ — 123 (2).ipa", Path.GetFileName(second));
  Assert.True(File.Exists(first));
  options.IpaNameAppId = options.IpaNameVersion = options.IpaNameMinimumOS = false;
  Assert.Equal("Fixture App.ipa", Path.GetFileName(await downloads.DownloadFileAsync(item, token)));
 }

 [Fact] public void DownloadNamesRespectUnicodeAndPortableFileLimits()
 {
  var item = new DownloadItem { Name = new string('a', 47) + "📱", ID = "123" };
  var options = new State { IpaNameAppId = true };
  var details = new IpaDetails { AppName = new string('b', 63) + "📱" };
  Assert.DoesNotContain('\uD83D', IpaFileName.Temporary(item));
  Assert.Equal(new string('b', 63) + " — 123", IpaFileName.Stem(item, details, options));

  details.AppName = new string('界', 64);
  details.Version = new string('版', 20);
  details.MinimumOS = new string('号', 12);
  var stem = IpaFileName.Stem(item, details, options);
  Assert.EndsWith(" — 123", stem);
  Assert.InRange(Encoding.UTF8.GetByteCount(stem + " (1000).ipa"), 1, 255);
  item.Name = "CON.txt";
  Assert.StartsWith("_CON.txt-", IpaFileName.Temporary(item));
  Assert.Equal("_CON.txt — 123", IpaFileName.Stem(item, new IpaDetails(), options));
 }

 sealed class NamingTool : IAppToolClient
 {
  public Task<Result> RunAsync(string[] args, CancellationToken ct, bool publish)
  {
   ct.ThrowIfCancellationRequested();
   using var zip = System.IO.Compression.ZipFile.Open(args[Array.IndexOf(args, "-o") + 1], System.IO.Compression.ZipArchiveMode.Create);
   using var writer = new StreamWriter(zip.CreateEntry("Payload/Fixture.app/Info.plist").Open());
   writer.Write("<plist><dict><key>CFBundleIdentifier</key><string>com.fixture</string><key>CFBundleName</key><string>Fixture App</string><key>CFBundleShortVersionString</key><string>1.2</string><key>MinimumOSVersion</key><string>17.0</string></dict></plist>");
   return Task.FromResult(new Result { Code = 0, Output = "{\"success\":true}" });
  }
 }

 [Fact] public void QueueRoundTripPreservesIdentityAndConvertsRunningToUncertainWithoutResuming()
 {
  using var root=new TempFolder();var store=new QueueArchiveStore(root.Path);var queue=new OperationQueueViewModel();
  queue.Start("Установка",new[]{new QueueSeed("one.ipa","One","1.0"){BundleID="com.one",FileSize=42,ModifiedTicks=7},new QueueSeed("two.ipa","Two","2.0")},"phone|False","Phone",_=>{},null,"account-hash");
  queue.Begin(1);queue.Result(null);queue.Begin(2);queue.Measure(35,"transfer");store.Save(queue);
  bool resumed=false;var restored=new OperationQueueViewModel();restored.Restore(store.Load(),(_,_)=>resumed=true);
  Assert.False(resumed);Assert.Equal(QueueItemState.Succeeded,restored.Items[0].State);Assert.Equal(42,restored.Items[0].Seed.FileSize);
  Assert.Equal(QueueItemState.Uncertain,restored.Items[1].State);Assert.Equal(35,restored.Items[1].Progress);Assert.Equal("account-hash",restored.Items[1].Batch.AccountKey);
  Assert.False(restored.ResumeCommand.CanExecute(null));
  File.WriteAllText(Path.Combine(root.Path,"operation-queue.json"),"broken");Assert.ThrowsAny<Exception>(()=>store.Load());Assert.Equal("broken",File.ReadAllText(Path.Combine(root.Path,"operation-queue.json")));
 }
 [Fact] public void ProxySettingsCreateChildEnvironmentWithoutChangingParentAndRejectStoredCredentials()
 {
  var state=new State{ProxyMode="Custom",ProxyUrl="socks5://127.0.0.1:1080"};var proxy=new ProxyConfiguration(()=>state);
  var before=Environment.GetEnvironmentVariable("HTTPS_PROXY");var changes=proxy.EnvironmentChanges();Assert.Contains("127.0.0.1:1080",changes["HTTPS_PROXY"]);
  var block=ProxyConfiguration.EnvironmentBlock(changes);Assert.True(block.EndsWith("\0\0"),"Environment block must end with two NULs");Assert.True(before==Environment.GetEnvironmentVariable("HTTPS_PROXY"),"Parent environment changed");
  state.ProxyMode="Direct";Assert.Null(proxy.EnvironmentChanges()["HTTPS_PROXY"]);Assert.Equal("*",proxy.EnvironmentChanges()["NO_PROXY"]);
  Assert.Throws<ArgumentException>(()=>ProxyConfiguration.Validate("http://user:secret@localhost:8080"));
  Assert.Throws<ArgumentException>(()=>ProxyConfiguration.Validate("file:///tmp/proxy"));
 }
 [Fact] public void SetPlanUsesOnlyCurrentAccountAndPrefersHighestKnownLocalVersion()
 {
  var apps=new[]{new AppRow{ID="123",Name="One"},new AppRow{ID="456",Name="Two"}};
  var rows=new[]{new LocalRow{AppStoreID="123",AppleAccount="other@example.com",Version="9.0",Path="foreign"},new LocalRow{AppStoreID="123",AppleAccount="me@example.com",Version="1.0",Path="old"},new LocalRow{AppStoreID="123",AppleAccount="me@example.com",Version="2.0",Path="new"},new LocalRow{AppStoreID="456",AppleAccount="Не указан",Path="unknown"}};
  var plan=AppSetInstallationPlan.Build(apps,rows,"me@example.com");Assert.Equal("new",Assert.Single(plan.Local).Path);Assert.Equal("456",Assert.Single(plan.Missing).ID);
 }
}
