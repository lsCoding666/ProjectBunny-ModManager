using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProjectBunny.Core.Services;

public sealed record ZzzCharacterEntry(
    string Id,
    string NameZh,
    string NameEn,
    IReadOnlyList<string> Aliases)
{
    public string GetDisplayName(bool isEnglish) => isEnglish ? NameEn : NameZh;

    public string GetSecondaryName(bool isEnglish) => isEnglish ? NameZh : NameEn;

    public string GetSelectorLabel(bool isEnglish)
    {
        if (string.Equals(NameZh, NameEn, StringComparison.OrdinalIgnoreCase))
        {
            return $"{NameZh}  [{Id}]";
        }
        return isEnglish
            ? $"{NameEn} · {NameZh}  [{Id}]"
            : $"{NameZh} · {NameEn}  [{Id}]";
    }
}

/// <summary>
/// Authoritative, unified Zenless Zone Zero character registry providing canonical CharacterId,
/// Chinese display name, English (GameBanana) display name, and alias normalization across
/// Fingerprint Profiles, Installed Mods grouping, Auto-Converter, and Capture Profile Wizard.
/// </summary>
public static class ZzzCharacterRegistry
{
    private static readonly object SyncLock = new();
    private static readonly Regex SlugCleanRegex = new(@"[^a-z0-9]+", RegexOptions.Compiled);
    private static readonly Regex NormalizeKeyRegex = new(@"[\s·・•\-_'\""\.]+", RegexOptions.Compiled);

    private static readonly IReadOnlyList<ZzzCharacterEntry> BuiltInCharacters =
    [
        // Protagonists
        new("belle", "铃", "Belle", ["法厄同", "Rin", "玲"]),
        new("wise", "哲", "Wise", ["Akira"]),
        new("pyrois", "佩洛伊斯", "Pyrois", []),

        // Void Hunters & Season 3 / v3.x Agents
        new("remielle", "蕾米埃尔", "Remielle Dan", ["Remielle", "Ramiel"]),
        new("lindverne", "林德薇恩", "Lindverne", ["林德薇恩·挽昼", "Lindverne Sunbringer", "中挽昼"]),
        new("eldreda", "挽昼·艾尔妲", "Eldreda", ["挽昼·艾尔达", "挽昼 · 艾尔达", "艾尔妲·挽昼", "挽昼", "Sunbringer"]),
        new("drekina", "德蕾琪娜", "Drekina", ["德蕾琪娜·挽昼", "小挽昼"]),
        new("robin", "知更鸟", "Robin", ["罗宾"]),
        new("kafka", "卡芙卡", "Kafka", []),
        new("phoenix-reffaella", "菲欧妮·蕾法爱菈", "Phoenix Reffaella", ["菲欧妮", "Phoenix"]),
        new("severian-lowell", "赛维里安·洛威尔", "Severian Lowell", ["赛维里安", "Severian"]),
        new("claret-flint", "克拉蕾·弗林特", "Claret Flint", ["克拉蕾", "Claret"]),
        new("roxy-ifrita-pryce", "洛克茜·伊芙莉塔·普莱斯", "Roxy Ifrita Pryce", ["洛克茜", "Roxy", "Roxy Ifrita"]),
        new("sigrid-de-lazur", "希格莉德·德拉叙尔", "Sigrid de L'Azur", ["希格莉德", "Sigrid"]),
        new("velina-airgid", "维琳娜·艾嘉德", "Velina Airgid", ["维琳娜", "Velina"]),
        new("norma-hollowell", "诺玛·霍洛韦尔", "Norma Hollowell", ["诺玛", "Norma"]),
        new("starlight-billy", "星徽·比利", "Starlight Billy", ["星徽骑士比利"]),
        new("promeia", "普罗米娅", "Promeia", []),
        new("cissia", "希希芙", "Cissia", []),

        // Angels of Delusion & Season 2 / v2.x Agents
        new("nangong-yu", "南宫羽", "Nangong Yu", ["Nangong"]),
        new("aria", "爱芮", "Aria", ["Airui"]),
        new("sunna", "千夏", "Sunna", ["Chinatsu"]),
        new("ye-shunguang", "叶瞬光", "Ye Shunguang", ["Shunguang"]),
        new("zhao", "照", "Zhao", ["赵"]),
        new("banyue", "般岳", "Banyue", []),
        new("dialyn", "琉音", "Dialyn", []),
        new("yidhari-murphy", "伊德海莉", "Yidhari Murphy", ["伊德海莉·墨菲", "Yidhari"]),
        new("lucia-elowen", "卢西娅·艾洛温", "Lucia Elowen", ["卢西娅", "Lucia"]),
        new("komano-manato", "狛野真斗", "Komano Manato", ["真斗", "Manato"]),
        new("orphie-magnusson", "奥菲丝", "Orphie Magnusson", ["奥菲", "Orphie"]),
        new("seed", "席德", "Seed", ["芙罗拉"]),
        new("alice-thymefield", "爱丽丝·泰姆菲尔德", "Alice Thymefield", ["爱丽丝", "Alice"]),
        new("yuzuha-ukinami", "浮波柚叶", "Yuzuha Ukinami", ["柚叶", "Yuzuha", "Ukinami Yuzuha"]),
        new("yixuan", "仪玄", "Yixuan", ["YiXuan", "Yi Xuan"]),
        new("ju-fufu", "橘福福", "Ju Fufu", ["福福", "Jufufu"]),
        new("pan-yinhu", "潘引壶", "Pan Yinhu", ["引壶"]),

        // Season 1 / v1.x Agents
        new("hoshimi-miyabi", "星见雅", "Hoshimi Miyabi", ["雅", "Miyabi"]),
        new("ellen-joe", "艾莲", "Ellen Joe", ["艾莲·乔", "Ellen"]),
        new("astra-yao", "耀嘉音", "Astra Yao", ["嘉音", "Astra"]),
        new("evelyn-chevalier", "伊芙琳", "Evelyn Chevalier", ["伊芙琳·舒瓦利耶", "Evelyn"]),
        new("vivian-banshee", "薇薇安", "Vivian Banshee", ["薇薇安·班希", "Vivian"]),
        new("hugo-vlad", "雨果", "Hugo Vlad", ["雨果·弗拉德", "Hugo"]),
        new("soldier-0-anby", "零号·安比", "Soldier 0 Anby", ["大安比", "S0 Anby"]),
        new("trigger", "扳机", "Trigger", []),
        new("pulchra-fellini", "波可娜", "Pulchra Fellini", ["波可娜·费里尼", "Pulchra"]),
        new("asaba-harumasa", "浅羽悠真", "Asaba Harumasa", ["悠真", "Harumasa"]),
        new("yanagi-tsukishiro", "月城柳", "Yanagi Tsukishiro", ["柳", "Yanagi", "Tsukishiro Yanagi"]),
        new("lighter", "莱特", "Lighter", []),
        new("burnice-white", "柏妮思", "Burnice White", ["柏妮思·怀特", "Burnice"]),
        new("caesar-king", "凯撒", "Caesar King", ["凯撒·金", "Caesar"]),
        new("jane-doe", "简", "Jane Doe", ["简·杜", "Jane"]),
        new("qingyi", "青衣", "Qingyi", []),
        new("seth-lowell", "赛斯", "Seth Lowell", ["赛斯·洛威尔", "Seth"]),
        new("zhu-yuan", "朱鸢", "Zhu Yuan", ["Zhuyuan"]),
        new("nicole-demara", "妮可", "Nicole Demara", ["妮可·德玛拉", "Nicole"]),
        new("anby-demara", "安比", "Anby Demara", ["安比·德玛拉", "Anby"]),
        new("billy-kid", "比利", "Billy Kid", ["比利·奇德", "Billy"]),
        new("nekomiya-mana", "猫又", "Nekomiya Mana", ["猫宫又奈", "Nekomata"]),
        new("von-lycaon", "莱卡恩", "Von Lycaon", ["冯·莱卡恩", "Lycaon"]),
        new("alexandrina-sebastiane", "丽娜", "Alexandrina Sebastiane", ["亚历山德丽娜", "Rina", "Alexandrina"]),
        new("corin-wickes", "可琳", "Corin Wickes", ["可琳·威克斯", "Corin"]),
        new("koleda-belobog", "珂蕾妲", "Koleda Belobog", ["珂蕾妲·贝洛伯格", "Koleda"]),
        new("grace-howard", "格莉丝", "Grace Howard", ["格莉丝·霍华德", "Grace"]),
        new("anton-ivanov", "安东", "Anton Ivanov", ["安东·伊万诺夫", "Anton"]),
        new("ben-bigger", "本", "Ben Bigger", ["本·比格", "Ben"]),
        new("soldier-11", "11号", "Soldier 11", ["十一号"]),
        new("soukaku", "苍角", "Soukaku", []),
        new("luciana-de-montefio", "露西", "Luciana de Montefio", ["露西亚娜", "Lucy", "Luciana"]),
        new("piper-wheel", "派派", "Piper Wheel", ["派派·韦尔", "Piper"])
    ];

    private static List<ZzzCharacterEntry>? _cachedAll;
    private static Dictionary<string, ZzzCharacterEntry>? _lookupByKey;

    public static string DynamicCacheFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DX12ModManager",
            "zzz-characters-extra.json");

    public static IReadOnlyList<ZzzCharacterEntry> GetAllCharacters()
    {
        lock (SyncLock)
        {
            EnsureInitializedLocked();
            return _cachedAll!.ToArray();
        }
    }

    public static ZzzCharacterEntry? Resolve(string? rawIdOrName)
    {
        if (string.IsNullOrWhiteSpace(rawIdOrName))
        {
            return null;
        }

        var trimmed = rawIdOrName.Trim();
        var norm = NormalizeKey(trimmed);
        if (string.IsNullOrEmpty(norm))
        {
            return null;
        }

        lock (SyncLock)
        {
            EnsureInitializedLocked();
            if (_lookupByKey!.TryGetValue(norm, out var exact))
            {
                return exact;
            }
        }

        return null;
    }

    public static string FormatCharacterName(string? rawIdOrName, bool isEnglish, string fallbackUncategorized = "未分类")
    {
        if (string.IsNullOrWhiteSpace(rawIdOrName)
            || rawIdOrName.Equals("未分类", StringComparison.OrdinalIgnoreCase)
            || rawIdOrName.Equals("Uncategorized", StringComparison.OrdinalIgnoreCase))
        {
            return isEnglish ? "Uncategorized" : fallbackUncategorized;
        }

        var entry = Resolve(rawIdOrName);
        return entry is not null ? entry.GetDisplayName(isEnglish) : rawIdOrName.Trim();
    }

    public static string ResolveGroupKey(string? rawCharacterId, string? rawCharacterName)
    {
        var byId = Resolve(rawCharacterId);
        if (byId is not null) return byId.Id;

        var byName = Resolve(rawCharacterName);
        if (byName is not null) return byName.Id;

        if (!string.IsNullOrWhiteSpace(rawCharacterName))
        {
            return rawCharacterName.Trim().ToLowerInvariant();
        }
        return "uncategorized";
    }

    /// <summary>
    /// Merges any newly released GameBanana ZZZ character categories (e.g. future v3.5+ characters)
    /// into the local dynamic roster so they immediately become selectable in CaptureProfileDialog.
    /// </summary>
    public static int MergeDynamicCategoryNames(IEnumerable<string> categoryNames)
    {
        var added = new List<ZzzCharacterEntry>();
        lock (SyncLock)
        {
            EnsureInitializedLocked();
            foreach (var raw in categoryNames)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var name = raw.Trim();
                if (_lookupByKey!.ContainsKey(NormalizeKey(name))) continue;

                var slug = ToSlugId(name);
                if (string.IsNullOrEmpty(slug)) continue;
                if (_lookupByKey.ContainsKey(NormalizeKey(slug))) continue;

                var entry = new ZzzCharacterEntry(slug, name, name, [name]);
                _cachedAll!.Add(entry);
                IndexEntryLocked(entry);
                added.Add(entry);
            }

            if (added.Count > 0)
            {
                SaveDynamicEntriesLocked();
            }
        }

        return added.Count;
    }

    /// <summary>
    /// Also ensures any custom character profile JSON on disk is present in the selectable roster.
    /// </summary>
    public static void EnsureProfileCharactersRegistered(IEnumerable<Models.CharacterProfile> profiles)
    {
        lock (SyncLock)
        {
            EnsureInitializedLocked();
            foreach (var p in profiles)
            {
                if (string.IsNullOrWhiteSpace(p.Id)) continue;
                if (_lookupByKey!.ContainsKey(NormalizeKey(p.Id))) continue;

                var zh = string.IsNullOrWhiteSpace(p.DisplayName) ? p.Id : p.DisplayName.Trim();
                var en = string.IsNullOrWhiteSpace(p.DisplayNameEn) ? p.Id : p.DisplayNameEn.Trim();
                var entry = new ZzzCharacterEntry(p.Id.Trim().ToLowerInvariant(), zh, en, p.Aliases ?? []);
                _cachedAll!.Add(entry);
                IndexEntryLocked(entry);
            }
        }
    }

    public static string ToSlugId(string name)
    {
        var lower = name.Trim().ToLowerInvariant();
        var slug = SlugCleanRegex.Replace(lower, "-").Trim('-');
        return slug;
    }

    private static string NormalizeKey(string text) =>
        NormalizeKeyRegex.Replace(text.Trim().ToLowerInvariant(), string.Empty);

    private static void EnsureInitializedLocked()
    {
        if (_cachedAll is not null && _lookupByKey is not null)
        {
            return;
        }

        _cachedAll = new List<ZzzCharacterEntry>(BuiltInCharacters.Count + 8);
        _lookupByKey = new Dictionary<string, ZzzCharacterEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in BuiltInCharacters)
        {
            _cachedAll.Add(entry);
            IndexEntryLocked(entry);
        }

        try
        {
            var path = DynamicCacheFilePath;
            if (File.Exists(path))
            {
                var extras = JsonSerializer.Deserialize<List<ZzzCharacterEntry>>(File.ReadAllText(path));
                if (extras is not null)
                {
                    foreach (var ex in extras)
                    {
                        if (string.IsNullOrWhiteSpace(ex.Id) || _lookupByKey.ContainsKey(NormalizeKey(ex.Id)))
                        {
                            continue;
                        }
                        _cachedAll.Add(ex);
                        IndexEntryLocked(ex);
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed dynamic cache.
        }
    }

    private static void IndexEntryLocked(ZzzCharacterEntry entry)
    {
        TryAddKey(entry.Id, entry);
        TryAddKey(entry.NameZh, entry);
        TryAddKey(entry.NameEn, entry);
        if (entry.Aliases is not null)
        {
            foreach (var alias in entry.Aliases)
            {
                TryAddKey(alias, entry);
            }
        }
    }

    private static void TryAddKey(string? raw, ZzzCharacterEntry entry)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var k = NormalizeKey(raw);
        if (!string.IsNullOrEmpty(k))
        {
            _lookupByKey!.TryAdd(k, entry);
        }
    }

    private static void SaveDynamicEntriesLocked()
    {
        try
        {
            var builtInIds = BuiltInCharacters.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var dynamicOnly = _cachedAll!.Where(c => !builtInIds.Contains(c.Id)).ToList();
            var path = DynamicCacheFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(dynamicOnly, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Best-effort cache write.
        }
    }
}
