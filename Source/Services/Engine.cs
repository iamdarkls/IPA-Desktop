using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.IO.Compression;

namespace IpaDesktop
{
    /// <summary>Фасад и точка сборки сервисов; сохраняет совместимый API для portable-сборок и проверок.</summary>
    public sealed partial class Engine
    {
        readonly SettingsStore settings;
        readonly IProcessRunner runner;
        readonly ToolLocator locator;
        readonly IAppToolClient tools;
        readonly AppCatalog catalog;
        readonly IpaArchiveCache archiveCache;
        readonly EngineUpdater updater;
        public string Root
        {
            get
            {
                return settings.Root;
            }
        }
        public string Downloads
        {
            get;
            private set;
        }
        public PurchaseHistory Purchases { get; private set; }
        public ProxyConfiguration Network { get; private set; }
        public AppVersions AppVersions { get; private set; }
        public IAppleLoginService AppleLogin { get; set; }
        public AccountRequestGuard AccountRequests { get; private set; }
        public State Settings
        {
            get
            {
                return settings.Settings;
            }
            set
            {
                settings.Settings = value;
            }
        }
        public Process Active
        {
            get
            {
                return runner.Active;
            }
        }
        public AppSetStore AppSets { get; private set; }
        public AppleSupportService AppleSupport { get; private set; }
        public DeviceService Devices
        {
            get;
            private set;
        }
        public LocalAppRepository LocalFiles
        {
            get;
            private set;
        }
        public ApplicationDownloads ApplicationDownloads
        {
            get;
            private set;
        }
        public Action<string> Log
        {
            get
            {
                return runner.Log;
            }
            set
            {
                runner.Log = value;
                catalog.Log = value;
                updater.Log = value;
                Devices.Log = value;
                ApplicationDownloads.Transfer = value;
            }
        }
        public Action<double> Progress
        {
            get
            {
                return updater.Progress;
            }
            set
            {
                updater.Progress = value;
            }
        }
        public Engine(string root) : this(root, null)
        {
        }
        public Engine(string root, IProcessRunner processRunner) : this(root, processRunner, RuntimePlatform.Windows ? new WindowsAppleSupportProbe() : new UnixAppleSupportProbe())
        {
        }
        public Engine(string root, IProcessRunner processRunner, IAppleSupportProbe appleSupportProbe)
        {
            settings = new SettingsStore(root);
            if(processRunner==null)RuntimePlatform.Bootstrap(settings);
            Downloads = Path.Combine(root, "Apps");
            Directory.CreateDirectory(Downloads);
            runner = processRunner ?? new ProcessRunner(Downloads);
            Network=new ProxyConfiguration(()=>Settings);
            if(runner is ProcessRunner native)native.NetworkEnvironment=exe=>Path.GetFileName(exe).StartsWith("ipatool",StringComparison.OrdinalIgnoreCase)?Network.EnvironmentChanges():null;
            locator = new ToolLocator(settings);
            var policy=processRunner==null ? new GuardedEnginePolicy(runner,()=>locator.Find("ipatool*.exe")) : null;
            var rawTools = new AppToolClient(runner, locator, policy);
            var protectionRoot = processRunner == null ? RuntimePlatform.DataRoot : root;
            AccountRequests = new AccountRequestGuard(Path.Combine(protectionRoot, "AccountProtection"));
            tools = new ProtectedAppToolClient(rawTools, AccountRequests);
            AppleLogin = new AppleLoginService(RuntimePlatform.Windows ? new ConPtyLoginFactory(Network.EnvironmentChanges) : new UnixLoginFactory(Network.EnvironmentChanges), delegate { return locator.Find("ipatool*.exe"); }, Downloads, rawTools, AccountRequests, policy == null ? null : policy.RequireAsync);
            AppVersions = new AppVersions(tools);
            Purchases = new PurchaseHistory(tools);
            catalog = new AppCatalog(settings, locator);
            updater = new EngineUpdater(settings, runner);
            AppleSupport = new AppleSupportService(appleSupportProbe);
            Devices = new DeviceService(runner, locator);
            DownloadWorkspace.Cleanup(Downloads);
            LocalFiles = new LocalAppRepository(Downloads, root);
            AppSets = new AppSetStore(root, Downloads);
            archiveCache = new IpaArchiveCache(settings.Root);
            ApplicationDownloads = new ApplicationDownloads(tools, Downloads, rawCache: archiveCache.Folder, cacheGiB: () => settings.Settings.IpaCacheGiB, nameSettings: () => settings.Settings);
        }
        public void Save()
        {
            settings.Save();
        }
        public string CurrentRoot
        {
            get
            {
                return locator.CurrentRoot;
            }
        }
        public string Binary(string pattern)
        {
            return locator.Find(pattern);
        }
        public Task<Result> Run(string exe, string[] args, CancellationToken ct, bool visible, bool publish)
        {
            return runner.Run(exe, args, ct, visible, publish);
        }
        public Task<Result> Tool(string[] args, CancellationToken ct, bool publish)
        {
            return tools.RunAsync(args, ct, publish);
        }
        public Task<List<AppRow>> CatalogSearch(string query, CancellationToken ct)
        {
            return catalog.SearchAsync(query, ct);
        }
        public Task<Release> Check(CancellationToken ct)
        {
            return updater.Check(ct);
        }
        public Task Install(Release release, CancellationToken ct)
        {
            return updater.Install(release, ct);
        }
        /// <summary>Получает опубликованные релизы комплекта устройства независимо от последнего GUI-релиза.</summary>
        public Task<Release> CheckDeviceTools(CancellationToken ct) { return updater.CheckDeviceTools(ct); }
        /// <summary>Сопоставляет источник, тег и наличие бинарников, а не только номер версии.</summary>
        public bool DeviceToolsCurrent(Release release) { return updater.DeviceToolsCurrent(release); }
        /// <summary>Устанавливает комплект в новую папку, проверяет CLI и сохраняет настройки после успеха.</summary>
        public Task InstallDeviceTools(Release release, CancellationToken ct) { return updater.InstallDeviceTools(release, ct); }
        /// <summary>Меняет местами текущий и предыдущий комплект устройства, сохраняя состояние ipatool.</summary>
        public void RollbackDeviceTools() { updater.RollbackDeviceTools(); }
        /// <summary>Возвращает предыдущую версию движка и сохраняет независимые пользовательские настройки.</summary>
        public void Rollback()
        {
            updater.Rollback();
        }
        // Compatibility API for portable builds and existing verification scripts.
        /// <summary>Экранирует один аргумент по правилам Windows, включая кавычки и завершающие обратные слеши.</summary>
        public static string Quote(string text)
        {
            return ProcessRunner.Quote(text);
        }
        public static void Ensure(Result result)
        {
            ToolResponse.Ensure(result);
        }
        public static Dictionary<string, object> Object(string output)
        {
            return ToolResponse.Object(output);
        }
        public static object Get(Dictionary<string, object> data, string key)
        {
            return ToolResponse.Get(data, key);
        }
        /// <summary>Извлекает доступные идентификаторы версий без подстановки неподтверждённых значений.</summary>
        public static List<string> VersionIds(string output)
        {
            return ToolResponse.VersionIds(output);
        }
        /// <summary>Извлекает приложения из JSON-вывода ipatool.</summary>
        public static List<AppRow> ParseApps(string output)
        {
            return ToolResponse.ParseApps(output);
        }
        /// <summary>Разбирает строки каталога и отбрасывает некорректные записи.</summary>
        public static List<AppRow> ParseCatalog(string text)
        {
            return ToolResponse.ParseCatalog(text);
        }
        /// <summary>Фильтрует объединённые каталоги по пользовательскому запросу.</summary>
        public static List<AppRow> MatchCatalog(string query, List<AppRow> custom, List<AppRow> catalog)
        {
            return ToolResponse.MatchCatalog(query, custom, catalog);
        }
        /// <summary>Объединяет источники по App Store ID, исключая повторяющиеся приложения.</summary>
        public static List<AppRow> MergeApps(IEnumerable<AppRow> local, IEnumerable<AppRow> online)
        {
            return ToolResponse.MergeApps(local, online);
        }
        public static void Extract(string zip, string destination)
        {
            EngineUpdater.Extract(zip, destination);
        }
    }
}

