using System.Text;
using System.Text.RegularExpressions;
using DemoFile;
using DemoFile.Game.Cs;

namespace CS2Clipper.Core.Archive;

public sealed record DemoCosmeticLoadout(
    HashSet<int> PaintKitIds,
    HashSet<int> StickerKitIds,
    HashSet<int> ItemDefIndices,
    HashSet<string> ModelPaths);

public sealed class ItemsGameIndex
{
    public Dictionary<int, string> PaintKits { get; } = new();
    public Dictionary<int, string> StickerMaterials { get; } = new();
    public Dictionary<int, string> ItemModelPaths { get; } = new();

    public static ItemsGameIndex LoadFromVpk(VpkDirectory vpk)
    {
        if (!vpk.Entries.TryGetValue("scripts/items/items_game.txt", out var entry))
            return new ItemsGameIndex();
        var bytes = VpkArchive.ReadEntryBytes(vpk, entry);
        return Parse(Encoding.UTF8.GetString(bytes));
    }

    public static ItemsGameIndex Parse(string itemsGameTxt)
    {
        var idx = new ItemsGameIndex();
        ParseSimpleKvSection(itemsGameTxt, "\"paint_kits\"", "name", idx.PaintKits);
        ParseSimpleKvSection(itemsGameTxt, "\"sticker_kits\"", "sticker_material", idx.StickerMaterials);
        ParseSimpleKvSection(itemsGameTxt, "\"items\"", "model_player", idx.ItemModelPaths);
        return idx;
    }

    private static void ParseSimpleKvSection(string text, string sectionHeader, string targetKey, Dictionary<int, string> output)
    {
        int start = text.IndexOf(sectionHeader, StringComparison.Ordinal);
        if (start < 0) return;

        int braceOpen = text.IndexOf('{', start + sectionHeader.Length);
        if (braceOpen < 0) return;

        int depth = 0;
        int curId = -1;
        bool hasCurId = false;
        int i = braceOpen;
        int len = text.Length;

        while (i < len)
        {
            char c = text[i];
            if (c == '{')
            {
                depth++;
                i++;
                continue;
            }
            if (c == '}')
            {
                depth--;
                if (depth == 1)
                {
                    hasCurId = false;
                    curId = -1;
                }
                if (depth <= 0)
                    break;
                i++;
                continue;
            }
            if (c == '/' && i + 1 < len && text[i + 1] == '/')
            {
                int nl = text.IndexOf('\n', i + 2);
                i = nl >= 0 ? nl + 1 : len;
                continue;
            }
            if (c == '"')
            {
                var token = ReadQuoted(text, ref i);
                if (depth == 1)
                {
                    hasCurId = int.TryParse(token, out curId);
                    continue;
                }
                if (depth == 2 && hasCurId && string.Equals(token, targetKey, StringComparison.OrdinalIgnoreCase))
                {
                    SkipWhitespace(text, ref i);
                    if (i < len && text[i] == '"')
                    {
                        var val = ReadQuoted(text, ref i);
                        if (!string.IsNullOrWhiteSpace(val))
                            output[curId] = val.Trim();
                    }
                    continue;
                }
                continue;
            }
            i++;
        }
    }

    private static string ReadQuoted(string text, ref int i)
    {
        i++; // skip opening quote
        int start = i;
        while (i < text.Length && text[i] != '"')
        {
            if (text[i] == '\\' && i + 1 < text.Length) i += 2;
            else i++;
        }
        var s = text[start..i];
        if (i < text.Length) i++; // skip closing quote
        return s;
    }

    private static void SkipWhitespace(string text, ref int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
    }
}

/// <summary>
/// Extracts equipped CS2 paintkits, stickers, gloves, knives, and agent models directly from a demo
/// and maps them to exact VPK asset paths via items_game.txt so Option 3+1 only slices/fetches used skins.
/// </summary>
public static partial class DemoCosmeticResolver
{
    private static readonly int[] StickerAttrIndices = [113, 117, 121, 125, 129];

    public static async Task<DemoCosmeticLoadout> ExtractEquippedCosmeticsAsync(string demoPath, CancellationToken ct = default)
    {
        var paintKits = new HashSet<int>();
        var stickerKits = new HashSet<int>();
        var itemDefs = new HashSet<int>();
        var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var parser = new CsDemoParser();

        void CaptureWeapon(CCSWeaponBase? w)
        {
            if (w == null) return;
            if (w.FallbackPaintKit > 0)
                paintKits.Add(w.FallbackPaintKit);

            var item = w.AttributeManager?.Item;
            if (item == null) return;
            if (item.ItemDefinitionIndex > 0)
                itemDefs.Add(item.ItemDefinitionIndex);

            void CaptureAttrList(CAttributeList? attrList)
            {
                var attrs = attrList?.Attributes;
                if (attrs == null) return;
                for (int i = 0; i < attrs.Count; i++)
                {
                    var a = attrs[i];
                    if (a == null) continue;
                    int attrDef = a.AttributeDefinitionIndex;
                    if (attrDef == 6) // set item texture prefab (paintkit)
                    {
                        int pk = (int)MathF.Round(a.Value);
                        if (pk > 0) paintKits.Add(pk);
                    }
                    else if (Array.IndexOf(StickerAttrIndices, attrDef) >= 0)
                    {
                        int sk = BitConverter.SingleToInt32Bits(a.Value);
                        if (sk > 0) stickerKits.Add(sk);
                    }
                }
            }

            CaptureAttrList(item.NetworkedDynamicAttributes);
            CaptureAttrList(item.AttributeList);
        }

        void CapturePlayerCosmetics(CCSPlayerController? ctrl)
        {
            var pawn = ctrl?.PlayerPawn;
            if (pawn == null) return;

            if (pawn.EconGloves?.ItemDefinitionIndex > 0)
            {
                itemDefs.Add(pawn.EconGloves.ItemDefinitionIndex);
                var gAttrs = pawn.EconGloves.NetworkedDynamicAttributes?.Attributes;
                if (gAttrs != null)
                {
                    for (int i = 0; i < gAttrs.Count; i++)
                    {
                        var a = gAttrs[i];
                        if (a != null && a.AttributeDefinitionIndex == 6)
                        {
                            int pk = (int)MathF.Round(a.Value);
                            if (pk > 0) paintKits.Add(pk);
                        }
                    }
                }
            }

            if (pawn.CBodyComponent is CBodyComponentSkeletonInstance bodySkel && bodySkel.SkeletonInstance?.ModelState is { } modelState)
            {
                var modelPath = modelState.Model.ToString();
                if (!string.IsNullOrWhiteSpace(modelPath) && modelPath.Contains('/'))
                    models.Add(modelPath.Replace('\\', '/'));
            }

            if (pawn.WeaponServices?.MyWeapons != null)
            {
                foreach (var handle in pawn.WeaponServices.MyWeapons)
                {
                    if (parser.GetEntityByHandle(handle) is CCSWeaponBase wb)
                        CaptureWeapon(wb);
                }
            }
        }

        parser.Source1GameEvents.ItemEquip += e =>
        {
            CapturePlayerCosmetics(e.Player);
        };

        parser.Source1GameEvents.RoundFreezeEnd += _ =>
        {
            foreach (var p in parser.Players)
                CapturePlayerCosmetics(p);
        };

        parser.Source1GameEvents.PlayerDeath += e =>
        {
            CapturePlayerCosmetics(e.Attacker);
            CapturePlayerCosmetics(e.Player);
        };

        await using var fs = File.OpenRead(demoPath);
        var reader = DemoFileReader.Create(parser, fs);
        await reader.ReadAllAsync(ct);

        return new DemoCosmeticLoadout(paintKits, stickerKits, itemDefs, models);
    }

    /// <summary>
    /// Resolves equipped cosmetic IDs/names to matching VPK entry paths inside the target build's pak01_dir.vpk.
    /// </summary>
    public static List<string> ResolveVpkPaths(
        DemoCosmeticLoadout loadout,
        ItemsGameIndex itemsGame,
        VpkDirectory targetVpk,
        bool includeAgentVo = false)
    {
        var paintTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in loadout.PaintKitIds)
        {
            if (itemsGame.PaintKits.TryGetValue(id, out var name) && name != "default" && name != "workshop_default")
                paintTokens.Add(name);
        }

        var stickerPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in loadout.StickerKitIds)
        {
            if (itemsGame.StickerMaterials.TryGetValue(id, out var mat) && !string.IsNullOrWhiteSpace(mat))
                stickerPrefixes.Add($"stickers/{mat.Replace('\\', '/').TrimStart('/')}");
        }

        var modelStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in loadout.ModelPaths)
            modelStems.Add(Path.GetFileNameWithoutExtension(m));
        foreach (var defId in loadout.ItemDefIndices)
        {
            if (itemsGame.ItemModelPaths.TryGetValue(defId, out var mp) && !string.IsNullOrWhiteSpace(mp))
                modelStems.Add(Path.GetFileNameWithoutExtension(mp));
        }

        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fullPath in targetVpk.Entries.Keys)
        {
            if (!includeAgentVo && fullPath.StartsWith("sounds/vo/agents/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (fullPath.StartsWith("panorama/images/econ/", StringComparison.OrdinalIgnoreCase))
                continue;

            if (fullPath.StartsWith("items/assets/paintkits/", StringComparison.OrdinalIgnoreCase) ||
                fullPath.StartsWith("weapons/paints/", StringComparison.OrdinalIgnoreCase))
            {
                var stem = Path.GetFileNameWithoutExtension(fullPath);
                if (paintTokens.Any(tok => MatchesTokenBoundary(stem, tok)))
                    matched.Add(fullPath);
            }
            else if (fullPath.StartsWith("stickers/", StringComparison.OrdinalIgnoreCase))
            {
                if (stickerPrefixes.Any(pref => fullPath.StartsWith(pref, StringComparison.OrdinalIgnoreCase)))
                    matched.Add(fullPath);
            }
            else if (fullPath.StartsWith("characters/models/", StringComparison.OrdinalIgnoreCase) &&
                     !fullPath.StartsWith("characters/models/shared/", StringComparison.OrdinalIgnoreCase))
            {
                var stem = Path.GetFileNameWithoutExtension(fullPath);
                if (modelStems.Any(ms => ms.Length >= 4 && !ms.Equals("default", StringComparison.OrdinalIgnoreCase) &&
                                         MatchesTokenBoundary(stem, ms)))
                    matched.Add(fullPath);
            }
        }

        return matched.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool MatchesTokenBoundary(string stem, string token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        int idx = 0;
        while (idx <= stem.Length - token.Length)
        {
            int hit = stem.IndexOf(token, idx, StringComparison.OrdinalIgnoreCase);
            if (hit < 0) return false;
            bool leftOk = hit == 0 || stem[hit - 1] is '_' or '-' or '/' or '.';
            int after = hit + token.Length;
            bool rightOk = after == stem.Length || stem[after] is '_' or '-' or '/' or '.';
            if (leftOk && rightOk) return true;
            idx = hit + 1;
        }
        return false;
    }
}
