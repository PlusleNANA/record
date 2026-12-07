using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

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

    private readonly Configuration configuration;
    private readonly WindowSystem windowSystem = new("HouseTimer");
    private readonly MainWindow mainWindow;

    private bool wasLoggedIn = false;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IClientState clientState,
        IObjectTable objectTable,
        IDataManager dataManager,
        IChatGui chatGui,
        IPluginLog pluginLog)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.dataManager = dataManager;
        this.chatGui = chatGui;
        this.pluginLog = pluginLog;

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
        // ログイン直後はプレイヤー情報がロードされていない場合があるため少し遅らせてチェック
        System.Threading.Tasks.Task.Delay(4000).ContinueWith(_ =>
        {
            CheckDemolitionWarnings();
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

    private void OnTerritoryChanged(ushort territoryId)
    {
        // プレイヤー情報取得まで少し待機
        System.Threading.Tasks.Task.Delay(1500).ContinueWith(_ =>
        {
            TryRecordHouseEntry(territoryId);
        });
    }

    private void TryRecordHouseEntry(ushort territoryId)
    {
        try
        {
            var territorySheet = this.dataManager.GetExcelSheet<TerritoryType>();
            if (territorySheet == null || !territorySheet.TryGetRow(territoryId, out var territory))
                return;

            // IntendedUse == 13 (Housing) または 14 (HousingIndoor / 室内) を判定
            // ※ハウス室内は IntendedUse == 14
            byte intendedUse = territory.TerritoryIntendedUse.RowId;
            if (intendedUse != 14)
                return;

            var localPlayer = this.objectTable.LocalPlayer;
            if (localPlayer == null)
                return;

            string charName = localPlayer.Name.TextValue;
            string worldName = localPlayer.HomeWorld.Value.Name.TextValue;
            if (string.IsNullOrEmpty(charName) || string.IsNullOrEmpty(worldName))
                return;

            string key = $"{charName}@{worldName}";
            string placeName = territory.PlaceName.Value.Name.TextValue;

            if (!this.configuration.Records.TryGetValue(key, out var record))
            {
                if (!this.configuration.AutoRegisterNewHouses)
                    return;

                record = new HouseRecord
                {
                    CharacterName = charName,
                    WorldName = worldName,
                    PlaceName = placeName,
                    TerritoryType = territoryId,
                    LastEnteredUtc = DateTime.UtcNow,
                    IsEnabled = true
                };
                this.configuration.Records[key] = record;
                SaveConfig();

                this.chatGui.Print($"[HouseTimer] 新規登録＆リセット: {key} ({placeName}) - 残り45日");
            }
            else if (record.IsEnabled)
            {
                record.LastEnteredUtc = DateTime.UtcNow;
                record.PlaceName = placeName;
                record.TerritoryType = territoryId;
                SaveConfig();

                this.chatGui.Print($"[HouseTimer] タイマーリセット: {key} ({placeName}) - 残り45日");
            }
        }
        catch (Exception ex)
        {
            this.pluginLog.Error(ex, "ハウス入室記録中にエラーが発生しました。");
        }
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
                MinimumSize = new Vector2(520, 260),
                MaximumSize = new Vector2(1000, 800)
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
                ImGui.TextWrapped("まだ記録がありません。自分のハウス（室内）に入ると自動で登録・カウントダウンが開始されます。");
                return;
            }

            if (ImGui.BeginTable("HouseTable", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("有効", ImGuiTableColumnFlags.WidthFixed, 40);
                ImGui.TableSetupColumn("キャラクター", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("最終入室 (日本時間)", ImGuiTableColumnFlags.WidthFixed, 135);
                ImGui.TableSetupColumn("撤去まで残り", ImGuiTableColumnFlags.WidthFixed, 110);
                ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 115);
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
                        ? new Vector4(1.0f, 0.3f, 0.3f, 1.0f)   // 赤
                        : remaining <= config.WarningThresholdDays
                            ? new Vector4(1.0f, 0.85f, 0.2f, 1.0f) // 黄
                            : new Vector4(0.4f, 1.0f, 0.5f, 1.0f); // 緑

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
                    this.plugin.SaveConfig();
                }

                ImGui.EndTable();
            }
        }
    }
}
