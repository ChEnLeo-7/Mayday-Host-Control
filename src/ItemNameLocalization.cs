using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace MaydayHostControl
{
    internal static class ItemNameLocalization
    {
        private static readonly Dictionary<string, Dictionary<string, string>> Tables = new(StringComparer.Ordinal);

        internal static string Get(string key, string id, string language)
        {
            if (!string.IsNullOrEmpty(key))
            {
                if (Table(language).TryGetValue(key, out var name)) return name;
                if (language != "en" && Table("en").TryGetValue(key, out name)) return name;
            }
            return id ?? string.Empty;
        }

        private static Dictionary<string, string> Table(string language)
        {
            if (Tables.TryGetValue(language, out var cached)) return cached;
            // Resource folders use the game's language identifiers, not the panel's locale codes.
            var folder = language switch
            {
                "zh-CN" => "schinese", "fr" => "french", "de" => "german", "es" => "spanish",
                "pt-BR" => "brazilian", "ru" => "russian", "ja" => "japanese", "ko" => "koreana",
                "pl" => "polish", _ => null
            };
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var path = folder == null ? "Loc" : "Loc/" + folder;
            try
            {
                foreach (var asset in Resources.LoadAll<TextAsset>(path))
                {
                    if (asset == null) continue;
                    try
                    {
                        // 官方 Mono profile 没有 DLR（IDynamicMetaObjectProvider 被裁剪），
                        // 不能用 JObject/JToken，改用纯 BCL 泛型反序列化。
                        var root = JsonConvert.DeserializeObject<Dictionary<string, object>>(asset.text);
                        if (root == null) continue;
                        if (folder == null)
                        {
                            // Base files store English and Turkish in rows. Ignore any nested overlays.
                            if (!root.TryGetValue("entries", out var rowsRaw) || !(rowsRaw is List<object> rows)) continue;
                            foreach (var rowRaw in rows)
                            {
                                if (!(rowRaw is Dictionary<string, object> row)) continue;
                                if (!row.TryGetValue("k", out var keyRaw) || !row.TryGetValue(language, out var valueRaw)) continue;
                                Add(result, keyRaw as string, valueRaw);
                            }
                        }
                        else
                        {
                            foreach (var pair in root) Add(result, pair.Key, pair.Value);
                        }
                    }
                    catch (JsonReaderException e)
                    {
                        Plugin.Log?.LogWarning("Invalid item translation resource " + path + "/" + asset.name + ": " + e.Message);
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("Unable to load item translations from " + path + ": " + e.Message);
            }
            if (result.Count > 0) Tables[language] = result;
            else Plugin.Log?.LogWarning("No item translations found for panel language " + language + " in " + path);
            return result;
        }

        private static void Add(Dictionary<string, string> table, string key, object value)
        {
            if (key == null || !key.StartsWith("item.", StringComparison.Ordinal)) return;
            var name = value as string;
            if (!string.IsNullOrWhiteSpace(name)) table[key] = name;
        }
    }
}
