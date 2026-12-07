using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using System;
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
            HelpMessage = "個人宅タイマーの一覧画面を開きます。"
        });
        this.commandManager.AddHandler(ShortCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "個人宅タイマーの一覧画面を開きます（短縮コマンド）。"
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
            this.framework.RunOnFrameworkThread(CheckDemolitionWarnings);
        });
    }

    private void CheckDemolitionWarnings()
    {
        var now = DateTime.UtcNow;
        foreach (var kvp in this.configuration.Records)
        {
            var record = kvp.Value;
            if (!record.IsEnabled) continue;

            var remaining = (record.LastEnteredUtc.AddDays(DemolitionDays) - now).TotalDays;
            if (remaining <= this.configuration.WarningThresholdDays)
            {
                if (remaining <= 0)
                {
                    this.chatGui.PrintError($"[HouseTimer] 【危険】{record.CharacterName}@{record.WorldName} のハウスが撤去期限（45日）を超過しています！");
                }
                else
                {
                    this.chatGui.PrintError($"[HouseTimer] 【警告】{record.CharacterName}@{record.WorldName} のハウス撤去まで残り {remaining:F1} 日です！");
                }
            }
        }
    }

    private void OnTerritoryChanged(uint territoryId)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            this.framework.RunOnFrameworkThread(() => TryRecordHouseEntry(territoryId));
        });
    }

    private unsafe (bool isValid, int ward, int plot, bool isFc) GetCurrentHouseInfo()
    {
        var hm = HousingManager.Instance();
        if (hm == null || hm->IndoorArea == null)
            return (false, -1, -1, false);

        int ward = hm->GetCurrentWard();
        int plot = hm->GetCurrentPlot();

        // FCハウス判定（FC宅は ward / plot が個人宅と異なる扱いやフラグを持つ）
        // 念のため GetCurrentIndoorHouseCategory が存在する環境向けにも安全に判定
        bool isFc = false;
        try
        {
            var category = hm->GetCurrentIndoorHouseCategory();
            if (category.ToString().Contains("FreeCompany", StringComparison.OrdinalIgnoreCase))
                isFc = true;
        }
        catch
        {
            // メソッド非対応バージョンでも落ちないようにフォールバック
        }

        // 個人宅（区画0以上・番地0以上）として有効か
        if (ward < 0 || plot < 0)
            return (false, ward, plot, isFc);

        return (true, ward, plot, isFc);
    }

    private void TryRecordHouseEntry(uint territoryId)
    {
        try
        {
            var territorySheet = this.dataManager.GetExcelSheet<TerritoryType>();
            if (territorySheet == null || !territorySheet.TryGetRow(territoryId, out var territory))
                return;

            // ハウス室内（TerritoryIntendedUse == 14）を判定
            uint intendedUse = territory.TerritoryIntendedUse.RowId;
            if (intendedUse != 14)
                return;

            var (isValid, ward, plot, isFc) = GetCurrentHouseInfo();
            if (!isValid || isFc)
                return;

            var localPlayer = this.objectTable.LocalPlayer;
            if (localPlayer == null)
                return;

            string charName = localPlayer.Name.ToString();
            string worldName = localPlayer.HomeWorld.Value.Name.ToString();
            if (string.IsNullOrEmpty(charName) || string.IsNullOrEmpty(worldName))
                return;

            string key = $"{charName}@{worldName}";
            string placeName = territory.PlaceName.Value.Name.ToString();
            string houseSignature = $"{territoryId}:{ward}:{plot}";

            if (!this.configuration.Records.TryGetValue(key, out var record))
            {
                if (!this.configuration.AutoRegisterNewHouses)
                    return;

                record = new HouseRecord
                {
                    CharacterName = charName,
                    WorldName = worldName,
                    PlaceName = $"{placeName} ({ward + 1}区 {plot + 1}番地)",
                    TerritoryType = territoryId,
                    LastEnteredUtc = DateTime.UtcNow,
                    IsEnabled = true
                };
                // 自分の家として識別情報を保持（既存のHouseRecordプロパティを壊さないようTag/メモ的にPlaceNameや拡張があれば利用）
                SetHouseSignature(record, houseSignature);

                this.configuration.Records[key] = record;
                SaveConfig();

                this.chatGui.Print($"[HouseTimer] 自分の個人宅を登録＆リセット: {key} ({record.PlaceName}) - 残り45日");
            }
            else if (record.IsEnabled)
            {
                var savedSignature = GetHouseSignature(record);

                // まだ自分の家が紐づいていない場合は、最初に入った個人宅を自分の家として固定
                if (string.IsNullOrEmpty(savedSignature))
                {
                    SetHouseSignature(record, houseSignature);
                    record.LastEnteredUtc = DateTime.UtcNow;
                    record.PlaceName = $"{placeName} ({ward + 1}区 {plot + 1}番地)";
                    record.TerritoryType = territoryId;
                    SaveConfig();

                    this.chatGui.Print($"[HouseTimer] 自分の個人宅として固定＆リセット: {key} ({record.PlaceName}) - 残り45日");
                    return;
                }

                // 登録済みの「自分の個人宅」と一致したときだけリセットする（他人の家は無視）
                if (!string.Equals(savedSignature, houseSignature, StringComparison.Ordinal))
                {
                    this.pluginLog.Information($"[HouseTimer] 別のハウス（{houseSignature}）のためスキップしました（登録済み: {savedSignature}）。");
                    return;
                }

                record.LastEnteredUtc = DateTime.UtcNow;
                record.PlaceName = $"{placeName} ({ward + 1}区 {plot + 1}番地)";
                record.TerritoryType = territoryId;
                SaveConfig();

                this.chatGui.Print($"[HouseTimer] タイマーリセット: {key} ({record.PlaceName}) - 残り45日");
            }
        }
        catch (Exception ex)
        {
            this.pluginLog.Error(ex, "ハウス入室記録中にエラーが発生しました。");
        }
    }

    // HouseRecordクラスを変更せずに区画・番地情報を保持するためのヘルパー
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> HouseSignatures = new();

    private static void SetHouseSignature(HouseRecord record, string signature)
    {
        var key = $"{record.CharacterName}@{record.WorldName}";
        HouseSignatures[key] = signature;
    }

    private static string? GetHouseSignature(HouseRecord record)
    {
        var key = $"{record.CharacterName}@{record.WorldName}";
        return HouseSignatures.TryGetValue(key, out var sig) ? sig : null;
    }

    public void SaveConfig()
    {
        this.pluginInterface.SavePluginConfig(this.configuration);
    }

    public Configuration Config => this.configuration;

    private class MainWindow : Window
    {
        private readonly Plugin plugin;

        public MainWindow(Plugin plugin) : base("HouseTimer - 個人宅・撤去タイマー管理###HouseTimerMain")
        {
            this.plugin = plugin;
            this.SizeConstraints = new WindowSizeConstraints
            {
                MinimumSize = new Vector2(650, 260),
                MaximumSize = new Vector2(1150, 800)
            };
        }

        public override void Draw()
        {
            var config = this.plugin.Config;
            var now = DateTime.UtcNow;

            bool autoReg = config.AutoRegisterNewHouses;
            if (ImGui.Checkbox("ハウス室内に入ったキャラを自動で新規登録する", ref autoReg))
            {
                config.AutoRegisterNewHouses = autoReg;
                this.plugin.SaveConfig();
            }

            ImGui.SameLine();
            ImGui.SetNextItemWidth(100);
            int warnDays = config.WarningThresholdDays;
            if (ImGui.InputInt("警告開始(残り日数)", ref warnDays))
            {
                config.WarningThresholdDays = Math.Clamp(warnDays, 1, 44);
                this.plugin.SaveConfig();
            }

            ImGui.Separator();

            if (config.Records.Count == 0)
            {
                ImGui.TextWrapped("まだ記録がありません。自分の個人宅（室内）に入ると自動で登録・カウントダウンが開始されます。");
                return;
            }

            if (ImGui.BeginTable("HouseTable", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("有効", ImGuiTableColumnFlags.WidthFixed, 40);
                ImGui.TableSetupColumn("キャラクター", ImGuiTableColumnFlags.WidthStretch, 1.5f);
                ImGui.TableSetupColumn("最終入室 (日本時間)", ImGuiTableColumnFlags.WidthFixed, 135);
                ImGui.TableSetupColumn("撤去まで残り", ImGuiTableColumnFlags.WidthFixed, 110);
                ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 165);
                ImGui.TableHeadersRow();

                string? keyToDelete = null;

                foreach (var kvp in config.Records.OrderBy(x => x.Value.LastEnteredUtc))
                {
                    var key = kvp.Key;
                    var rec = kvp.Value;

                    ImGui.TableNextRow();

                    // 1. 有効チェック
                    ImGui.TableNextColumn();
                    bool enabled = rec.IsEnabled;
                    if (ImGui.Checkbox($"##en_{key}", ref enabled))
                    {
                        rec.IsEnabled = enabled;
                        this.plugin.SaveConfig();
                    }

                    // 2. キャラ名＆場所
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{rec.CharacterName}@{rec.WorldName}");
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
                    if (ImGui.Button($"再設定##rebind_{key}"))
                    {
                        HouseSignatures.TryRemove(key, out _);
                        this.plugin.chatGui.Print($"[HouseTimer] {key} の個人宅紐づけを解除しました。次に個人宅室内に入った家を登録します。");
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
                    HouseSignatures.TryRemove(keyToDelete, out _);
                    this.plugin.SaveConfig();
                }

                ImGui.EndTable();
            }
        }
    }
}
