using Dalamud.Configuration;
using System;
using System.Collections.Generic;

namespace HouseTimer;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    // キー: "キャラ名@ワールド名"
    public Dictionary<string, HouseRecord> Records { get; set; } = new();

    // 警告を出し始める残り日数（デフォルト15日＝30日経過時点）
    public int WarningThresholdDays { get; set; } = 15;

    // 誤リセット防止用：自分の家以外の入室を無視するための「最後にリセットしたエリア名」メモなど
    public bool AutoRegisterNewHouses { get; set; } = true;
}

[Serializable]
public class HouseRecord
{
    public string CharacterName { get; set; } = string.Empty;
    public string WorldName { get; set; } = string.Empty;
    public string PlaceName { get; set; } = string.Empty;
    public uint TerritoryType { get; set; }
    public DateTime LastEnteredUtc { get; set; }
    public bool IsEnabled { get; set; } = true;
}
