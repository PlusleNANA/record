using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace HouseTimer;

public sealed class Plugin : IDalamudPlugin
{
    public string Name => "HouseTimer";
    private const string CommandName = "/housetimer";
    private const string ShortCommandName = "/ht";

    // FF14のハウス撤去期限（45日）
    private const double DemolitionDays = 45.0;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IDataManager dataManager;
    private readonly IChatGui chatGui;
    private readonly IPluginLog pluginLog;
    private readonly IFramework framework;

    private readonly Configuration configuration;
    private readonly WindowSystem windowSystem = new("HouseTimer");
    private readonly MainWindow mainWindow;

    // 各レコードキー（例: "キャラ@ワールド:個人宅"）ごとの識別情報（"territoryId:ward:plot"）
    private static readonly ConcurrentDictionary<string, string> RecordHouseSignatures = new();

    // 各レコードキーの種別ラベル（"個人宅" または "FCハウス"）
    private static readonly ConcurrentDictionary<string, string> RecordHouseKinds = new();

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IClientState clientState,
        IObjectTable objectTable,
        IDataManager dataManager,
        IChatGui chatGui,
        IPluginLog pluginLog,
        IFramework framework)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.dataManager = dataManager;
        this.chatGui = chatGui;
        this.pluginLog = pluginLog;
        this.framework = framework;

        this.configuration = this.pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        this.mainWindow = new MainWindow(this);
        this.windowSystem.AddWindow(this.mainWindow);

        this.commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "ハウス撤去タイマーの一覧・手動登録画面を開きます。"
        });
        this.commandManager.AddHandler(ShortCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "ハウス撤去タイマーの一覧・手動登録画面を開きます（短縮コマンド）。"
        });

        this.pluginInterface.UiBuilder.Draw += DrawUI;
        this.pluginInterface.UiBuilder.OpenConfigUi += OpenMainUI;
        this.pluginInterface.UiBuilder.OpenMainUi += OpenMainUI;

        this.clientState.TerritoryChanged += OnTerritoryChanged;
        this.clientState.Login += OnLogin;
    }

    public void Dispose()
    {
        this.clientState.TerritoryChanged -= OnTerritoryChanged;
        this.clientState.Login -= OnLogin;

        this.pluginInterface.UiBuilder.Draw -= DrawUI;
        this.pluginInterface.UiBuilder.OpenConfigUi -= OpenMainUI;
        this.pluginInterface.UiBuilder.OpenMainUi -= OpenMainUI;

        this.windowSystem.RemoveAllWindows();
        this.commandManager.RemoveHandler(CommandName);
        this.commandManager.RemoveHandler(ShortCommandName);
    }

    private void OnCommand(string command, string args)
    {
        OpenMainUI();
    }

    private void OpenMainUI()
    {
        this.mainWindow.IsOpen = true;
    }

    private void DrawUI()
    {
        this.windowSystem.Draw();
    }

    private void OnLogin()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(4000);
            _ = this.framework.RunOnFrameworkThread(CheckDemolitionWarnings);
        });
    }

    private void CheckDemolitionWarnings()
    {
        var now = DateTime.UtcNow;
        foreach (var kvp in this.configuration.Records)
        {
            var record = kvp.Value;
            if (!record.IsEnabled) continue;

            string kind = GetKindLabel(kvp.Key, record);
            var remaining = (record.LastEnteredUtc.AddDays(DemolitionDays) - now).TotalDays;
            if (remaining <= this.configuration.WarningThresholdDays)
            {
                if (remaining <= 0)
                {
                    this.chatGui.PrintError($"[HouseTimer] 【危険】{record.CharacterName}@{record.WorldName} [{kind}] のハウスが撤去期限（45日）を超過しています！");
                }
                else
                {
                    this.chatGui.PrintError($"[HouseTimer] 【警告】{record.CharacterName}@{record.WorldName} [{kind}] のハウス撤去まで残り {remaining:F1} 日です！");
                }
            }
        }
    }

    private void OnTerritoryChanged(uint territoryId)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            _ = this.framework.RunOnFrameworkThread(() => TryResetRegisteredHouse(territoryId));
        });
    }

    private unsafe (bool hasPlot, int ward, int plot) GetCurrentWardAndPlot()
    {
        var hm = HousingManager.Instance();
        if (hm == null)
            return (false, -1, -1);

        int ward = hm->GetCurrentWard();
        int plot = hm->GetCurrentPlot();

        if (ward < 0 || plot < 0)
            return (false, ward, plot);

        return (true, ward, plot);
    }

    private (bool ok, string charName, string worldName, uint territoryId, string placeLabel, string signature, string error) CollectCurrentLocationInfo()
    {
        var localPlayer = this.objectTable.LocalPlayer;
        if (localPlayer == null)
            return (false, "", "", 0, "", "", "キャラクター情報を取得できません（ログイン中か確認してください）。");

        string charName = localPlayer.Name.ToString();
        string worldName = localPlayer.HomeWorld.Value.Name.ToString();
        if (string.IsNullOrEmpty(charName) || string.IsNullOrEmpty(worldName))
            return (false, "", "", 0, "", "", "キャラクター名またはワールド名を取得できません。");

        uint territoryId = this.clientState.TerritoryType;
        var territorySheet = this.dataManager.GetExcelSheet<TerritoryType>();
        if (territorySheet == null || !territorySheet.TryGetRow(territoryId, out var territory))
            return (false, "", "", 0, "", "", "エリア情報を取得できません。");

        uint intendedUse = territory.TerritoryIntendedUse.RowId;
        if (intendedUse != 14)
            return (false, "", "", 0, "", "", "現在はハウス室内ではありません。ハウス室内に入ってから登録してください。");

        string basePlaceName = territory.PlaceName.Value.Name.ToString();
        var (hasPlot, ward, plot) = GetCurrentWardAndPlot();

        string placeLabel = hasPlot
            ? $"{basePlaceName} ({ward + 1}区 {plot + 1}番地)"
            : basePlaceName;

        string signature = hasPlot
            ? $"{territoryId}:{ward}:{plot}"
            : $"{territoryId}:any";

        return (true, charName, worldName, territoryId, placeLabel, signature, "");
    }

    /// <summary>
    /// 現在のキャラ＆場所で「個人宅」または「FCハウス」を手動登録・更新する
    /// </summary>
    public void RegisterCurrentHouseManual(string kindLabel)
    {
        try
        {
            var info = CollectCurrentLocationInfo();
            if (!info.ok)
            {
                this.chatGui.PrintError($"[HouseTimer] {info.error}");
                return;
            }

            string recordKey = $"{info.charName}@{info.worldName}:{kindLabel}";

            if (!this.configuration.Records.TryGetValue(recordKey, out var record))
            {
                record = new HouseRecord
                {
                    CharacterName = info.charName,
                    WorldName = info.worldName,
                    PlaceName = $"[{kindLabel}] {info.placeLabel}",
                    TerritoryType = info.territoryId,
                    LastEnteredUtc = DateTime.UtcNow,
                    IsEnabled = true
                };
                this.configuration.Records[recordKey] = record;
            }
            else
            {
                record.CharacterName = info.charName;
                record.WorldName = info.worldName;
                record.PlaceName = $"[{kindLabel}] {info.placeLabel}";
                record.TerritoryType = info.territoryId;
                record.LastEnteredUtc = DateTime.UtcNow;
                record.IsEnabled = true;
            }

            RecordHouseKinds[recordKey] = kindLabel;
            RecordHouseSignatures[recordKey] = info.signature;
            SaveConfig();

            this.chatGui.Print($"[HouseTimer] {kindLabel} を登録しました: {info.charName}@{info.worldName} ({info.placeLabel}) - 残り45日");
        }
        catch (Exception ex)
        {
            this.pluginLog.Error(ex, "手動ハウス登録中にエラーが発生しました。");
            this.chatGui.PrintError("[HouseTimer] 手動登録中にエラーが発生しました。");
        }
    }

    /// <summary>
    /// ハウス室内に入ったとき、登録済みの自分の個人宅／FCハウスと一致するものだけタイマーをリセットする
    /// </summary>
    private void TryResetRegisteredHouse(uint territoryId)
    {
        try
        {
            var territorySheet = this.dataManager.GetExcelSheet<TerritoryType>();
            if (territorySheet == null || !territorySheet.TryGetRow(territoryId, out var territory))
                return;

            // ハウス室内（TerritoryIntendedUse == 14）以外は対象外
            if (territory.TerritoryIntendedUse.RowId != 14)
                return;

            var localPlayer = this.objectTable.LocalPlayer;
            if (localPlayer == null)
                return;

            string charName = localPlayer.Name.ToString();
            string worldName = localPlayer.HomeWorld.Value.Name.ToString();
            if (string.IsNullOrEmpty(charName) || string.IsNullOrEmpty(worldName))
                return;

            string basePlaceName = territory.PlaceName.Value.Name.ToString();
            var (hasPlot, ward, plot) = GetCurrentWardAndPlot();
            string placeLabel = hasPlot ? $"{basePlaceName} ({ward + 1}区 {plot + 1}番地)" : basePlaceName;
            string currentSig = hasPlot ? $"{territoryId}:{ward}:{plot}" : $"{territoryId}:any";
            string fallbackSig = $"{territoryId}:any";

            bool anyUpdated = false;

            foreach (var kvp in this.configuration.Records)
            {
                string key = kvp.Key;
                var record = kvp.Value;
                if (!record.IsEnabled) continue;

                // このキャラクターのレコードか確認
                bool isSameChar = string.Equals(record.CharacterName, charName, StringComparison.Ordinal)
                               && string.Equals(record.WorldName, worldName, StringComparison.Ordinal);
                if (!isSameChar) continue;

                bool matched = false;
                if (RecordHouseSignatures.TryGetValue(key, out var savedSig) && !string.IsNullOrEmpty(savedSig))
                {
                    matched = string.Equals(savedSig, currentSig, StringComparison.Ordinal)
                           || string.Equals(savedSig, fallbackSig, StringComparison.Ordinal);
                }
                else
                {
                    // 再起動後などでメモリ上のSignatureがまだない場合は TerritoryType で照合
                    matched = record.TerritoryType == territoryId;
                    if (matched)
                    {
                        RecordHouseSignatures[key] = currentSig;
                    }
                }

                if (!matched) continue;

                string kindLabel = GetKindLabel(key, record);
                record.LastEnteredUtc = DateTime.UtcNow;
                record.TerritoryType = territoryId;
                if (!record.PlaceName.StartsWith("[", StringComparison.Ordinal))
                {
                    record.PlaceName = $"[{kindLabel}] {placeLabel}";
                }
                else
                {
                    record.PlaceName = $"[{kindLabel}] {placeLabel}";
                }

                anyUpdated = true;
                this.chatGui.Print($"[HouseTimer] タイマーリセット [{kindLabel}]: {charName}@{worldName} ({placeLabel}) - 残り45日");
            }

            if (anyUpdated)
            {
                SaveConfig();
            }
        }
        catch (Exception ex)
        {
            this.pluginLog.Error(ex, "ハウス入室記録中にエラーが発生しました。");
        }
    }

    private static string GetKindLabel(string key, HouseRecord record)
    {
        if (RecordHouseKinds.TryGetValue(key, out var kind) && !string.IsNullOrEmpty(kind))
            return kind;

        if (key.EndsWith(":FCハウス", StringComparison.Ordinal) || record.PlaceName.Contains("FCハウス", StringComparison.Ordinal))
            return "FCハウス";

        return "個人宅";
    }

    public void SaveConfig()
    {
        this.pluginInterface.SavePluginConfig(this.configuration);
    }

    public Configuration Config => this.configuration;

    private class MainWindow : Window
    {
        private readonly Plugin plugin;

        public MainWindow(Plugin plugin) : base("HouseTimer - 個人宅・FCハウス撤去タイマー###HouseTimerMain")
        {
            this.plugin = plugin;
            this.SizeConstraints = new WindowSizeConstraints
            {
                MinimumSize = new Vector2(680, 280),
                MaximumSize = new Vector2(1200, 800)
            };
        }

        public override void Draw()
        {
            var config = this.plugin.Config;
            var now = DateTime.UtcNow;

            // 手動登録エリア
            ImGui.TextUnformatted("現在のハウス室内を手動登録:");
            ImGui.SameLine();
            if (ImGui.Button("個人宅として登録"))
            {
                this.plugin.RegisterCurrentHouseManual("個人宅");
            }
            ImGui.SameLine();
            if (ImGui.Button("FCハウスとして登録"))
            {
                this.plugin.RegisterCurrentHouseManual("FCハウス");
            }

            ImGui.SameLine();
            ImGui.SetNextItemWidth(90);
            int warnDays = config.WarningThresholdDays;
            if (ImGui.InputInt("警告(残り日数)", ref warnDays))
            {
                config.WarningThresholdDays = Math.Clamp(warnDays, 1, 44);
                this.plugin.SaveConfig();
            }

            ImGui.Separator();

            if (config.Records.Count == 0)
            {
                ImGui.TextWrapped("まだ登録がありません。自分の個人宅またはFCハウスの室内に入り、上の「個人宅として登録」「FCハウスとして登録」ボタンを押してください。登録済みのハウスに入ったときだけ自動で45日にリセットされます。");
                return;
            }

            if (ImGui.BeginTable("HouseTable", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("有効", ImGuiTableColumnFlags.WidthFixed, 40);
                ImGui.TableSetupColumn("キャラクター / 種別", ImGuiTableColumnFlags.WidthStretch, 1.6f);
                ImGui.TableSetupColumn("最終入室 (日本時間)", ImGuiTableColumnFlags.WidthFixed, 135);
                ImGui.TableSetupColumn("撤去まで残り", ImGuiTableColumnFlags.WidthFixed, 110);
                ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 115);
                ImGui.TableHeadersRow();

                string? keyToDelete = null;

                foreach (var kvp in config.Records.OrderBy(x => x.Value.LastEnteredUtc))
                {
                    var key = kvp.Key;
                    var rec = kvp.Value;
                    string kindLabel = GetKindLabel(key, rec);

                    ImGui.TableNextRow();

                    // 1. 有効チェック
                    ImGui.TableNextColumn();
                    bool enabled = rec.IsEnabled;
                    if (ImGui.Checkbox($"##en_{key}", ref enabled))
                    {
                        rec.IsEnabled = enabled;
                        this.plugin.SaveConfig();
                    }

                    // 2. キャラ名・種別＆場所
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{rec.CharacterName}@{rec.WorldName} [{kindLabel}]");
                    if (!string.IsNullOrEmpty(rec.PlaceName))
                    {
                        ImGui.TextDisabled(rec.PlaceName);
                    }

                    // 3. 最終入室日時（JST変換）
                    ImGui.TableNextColumn();
                    var jstTime = rec.LastEnteredUtc.AddHours(9);
                    ImGui.TextUnformatted(jstTime.ToString("yyyy/MM/dd HH:mm"));

                    // 4. 残り日数
                    ImGui.TableNextColumn();
                    var remaining = (rec.LastEnteredUtc.AddDays(DemolitionDays) - now).TotalDays;
                    Vector4 color = remaining <= 7
                        ? new Vector4(1.0f, 0.3f, 0.3f, 1.0f)
                        : remaining <= config.WarningThresholdDays
                            ? new Vector4(1.0f, 0.85f, 0.2f, 1.0f)
                            : new Vector4(0.4f, 1.0f, 0.5f, 1.0f);

                    ImGui.TextColored(color, remaining <= 0 ? "期限超過!" : $"あと {remaining:F1} 日");

                    // 5. 操作ボタン
                    ImGui.TableNextColumn();
                    if (ImGui.Button($"リセット##rst_{key}"))
                    {
                        rec.LastEnteredUtc = DateTime.UtcNow;
                        this.plugin.SaveConfig();
                    }
                    ImGui.SameLine();
                    if (ImGui.Button($"削除##del_{key}"))
                    {
                        keyToDelete = key;
                    }
                }

                if (keyToDelete != null)
                {
                    config.Records.Remove(keyToDelete);
                    RecordHouseSignatures.TryRemove(keyToDelete, out _);
                    RecordHouseKinds.TryRemove(keyToDelete, out _);
                    this.plugin.SaveConfig();
                }

                ImGui.EndTable();
            }
        }
    }
}
