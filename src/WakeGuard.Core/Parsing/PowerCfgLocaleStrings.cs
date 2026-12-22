using WakeGuard.Core.Models;

namespace WakeGuard.Core.Parsing;

/// <summary>
/// Isolates localized powercfg output headers and tokens so additional languages
/// can be supported without modifying parser logic.
/// </summary>
public sealed class PowerCfgLocaleStrings
{
    public static PowerCfgLocaleStrings English { get; } = new(
        noneMarker: "None.",
        categoryHeaders: new Dictionary<string, PowerRequestCategory>(StringComparer.OrdinalIgnoreCase)
        {
            ["DISPLAY:"] = PowerRequestCategory.Display,
            ["SYSTEM:"] = PowerRequestCategory.System,
            ["AWAYMODE:"] = PowerRequestCategory.AwayMode,
            ["EXECUTION:"] = PowerRequestCategory.Execution,
            ["PERFBOOST:"] = PowerRequestCategory.PerfBoost,
            ["ACTIVELOCKSCREEN:"] = PowerRequestCategory.ActiveLockScreen
        },
        callerTypePrefixes: new Dictionary<string, CallerType>(StringComparer.OrdinalIgnoreCase)
        {
            ["[PROCESS]"] = CallerType.Process,
            ["[SERVICE]"] = CallerType.Service,
            ["[DRIVER]"] = CallerType.Driver,
            // German
            ["[PROZESS]"] = CallerType.Process,
            ["[DIENST]"] = CallerType.Service,
            ["[TREIBER]"] = CallerType.Driver,
            // French
            ["[PROCESSUS]"] = CallerType.Process,
            ["[PILOTE]"] = CallerType.Driver,
            // Spanish
            ["[PROCESO]"] = CallerType.Process,
            ["[SERVICIO]"] = CallerType.Service,
            ["[CONTROLADOR]"] = CallerType.Driver,
            // Italian
            ["[PROCESSO]"] = CallerType.Process,
            ["[SERVIZIO]"] = CallerType.Service,
            // Portuguese
            ["[SERVIÇO]"] = CallerType.Service,
            ["[SERVICO]"] = CallerType.Service,
            // Dutch
            ["[PROCES]"] = CallerType.Process,
            ["[STUURPROGRAMMA]"] = CallerType.Driver,
            // Polish
            ["[USŁUGA]"] = CallerType.Service,
            ["[STEROWNIK]"] = CallerType.Driver,
            // Swedish
            ["[TJÄNST]"] = CallerType.Service,
            ["[DRIVRUTIN]"] = CallerType.Driver,
            // Finnish
            ["[PROSESSI]"] = CallerType.Process,
            ["[PALVELU]"] = CallerType.Service,
            ["[OHJAIN]"] = CallerType.Driver,
            // Russian
            ["[ПРОЦЕСС]"] = CallerType.Process,
            ["[СЛУЖБА]"] = CallerType.Service,
            ["[ДРАЙВЕР]"] = CallerType.Driver,
            // Japanese
            ["[プロセス]"] = CallerType.Process,
            ["[サービス]"] = CallerType.Service,
            ["[ドライバー]"] = CallerType.Driver,
            // Chinese (Simplified / Traditional)
            ["[进程]"] = CallerType.Process,
            ["[服务]"] = CallerType.Service,
            ["[驱动程序]"] = CallerType.Driver,
            ["[處理程序]"] = CallerType.Process,
            ["[服務]"] = CallerType.Service,
            ["[驅動程式]"] = CallerType.Driver,
            // Korean
            ["[프로세스]"] = CallerType.Process,
            ["[서비스]"] = CallerType.Service,
            ["[드라이버]"] = CallerType.Driver
        },
        requestTypeTokens: new Dictionary<string, PowerRequestTypeFlags>(StringComparer.OrdinalIgnoreCase)
        {
            ["DISPLAY"] = PowerRequestTypeFlags.Display,
            ["SYSTEM"] = PowerRequestTypeFlags.System,
            ["AWAYMODE"] = PowerRequestTypeFlags.AwayMode,
            ["EXECUTION"] = PowerRequestTypeFlags.Execution,
            ["PERFBOOST"] = PowerRequestTypeFlags.PerfBoost,
            ["ACTIVELOCKSCREEN"] = PowerRequestTypeFlags.ActiveLockScreen
        },
        noneMarkers: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "None.", "None",
            "Keine.", "Keine", "Kein.", "Kein",
            "Aucun.", "Aucun", "Aucune.", "Aucune",
            "Ninguno.", "Ninguno", "Ninguna.", "Ninguna",
            "Nessuno.", "Nessuno", "Nessuna.", "Nessuna",
            "Nenhum.", "Nenhum", "Nenhuma.", "Nenhuma",
            "Geen.", "Geen",
            "Brak.", "Brak",
            "Inga.", "Inga", "Ingen.", "Ingen",
            "Ei mitään.", "Ei mitään",
            "Нет.", "Нет",
            "なし。", "なし",
            "无。", "无", "無。", "無",
            "없음.", "없음"
        });

    public PowerCfgLocaleStrings(
        string noneMarker,
        IReadOnlyDictionary<string, PowerRequestCategory> categoryHeaders,
        IReadOnlyDictionary<string, CallerType> callerTypePrefixes,
        IReadOnlyDictionary<string, PowerRequestTypeFlags> requestTypeTokens,
        IReadOnlySet<string>? noneMarkers = null)
    {
        NoneMarker = noneMarker;
        CategoryHeaders = categoryHeaders;
        CallerTypePrefixes = callerTypePrefixes;
        RequestTypeTokens = requestTypeTokens;
        if (noneMarkers is not null)
        {
            NoneMarkers = noneMarkers;
        }
        else
        {
            NoneMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { noneMarker };
        }
    }

    public string NoneMarker { get; }
    public IReadOnlySet<string> NoneMarkers { get; }
    public IReadOnlyDictionary<string, PowerRequestCategory> CategoryHeaders { get; }
    public IReadOnlyDictionary<string, CallerType> CallerTypePrefixes { get; }
    public IReadOnlyDictionary<string, PowerRequestTypeFlags> RequestTypeTokens { get; }
}
