using System.Collections.Generic;
using System.Linq;
using BepInEx.Bootstrap;
using KKAPI.Maker;
using KKAPI.Studio;
using KKAPI.Utilities;
using Studio;
using UnityEngine;

namespace AssetImport
{
    /// <summary>
    /// Read-only overview of imported assets and mesh swaps (Maker: the character, Studio: the scene) with their stored sizes.
    /// </summary>
    internal static class InfoWindow
    {
        private const int WindowId = 33363;
        private static readonly string[] ClothesNames = { "Top", "Bottom", "Bra", "Underwear", "Gloves", "Pantyhose", "Socks", "Shoes" };
        private static readonly Color ImportColor = new Color(0.45f, 0.9f, 0.45f);
        private static readonly Color SwapColor = new Color(1f, 0.6f, 0.2f);
        private static readonly Color SizeColor = Color.yellow;
        private static readonly Color AppliedColor = new Color(0.45f, 0.9f, 0.45f);
        private static readonly Color WarningColor = new Color(1f, 0.6f, 0.2f);
        private static readonly Color InactiveColor = Color.grey;
        private static readonly Color MissingColor = new Color(1f, 0.35f, 0.35f);

        internal static bool Visible;
        private static Rect _rect = new Rect(760, 40, 620, 520);
        private static Vector2 _scroll;
        private static bool _selectedOnly;
        private static float _nextRefresh;
        private static readonly List<Section> Sections = new List<Section>();
        private static readonly Dictionary<string, bool> Expanded = new Dictionary<string, bool>(); // user's choice per section / group, survives rebuilds
        private static long _total;
        private static GUIStyle _title;
        private static GUIStyle _chip;
        private static GUIStyle _wrapTitle;
        private static GUIStyle _wrapChip;
        private const float MaxLabelWidth = 300;

        private class Section
        {
            public string Title;
            public long Size;
            public int Imports, Swaps;
            public readonly HashSet<string> Counted = new HashSet<string>(); // files are stored once per character / scene
            public readonly List<Group> Groups = new List<Group>();

            public Group Group(int order, string title, string status = null, Color statusColor = default)
            {
                Group group = Groups.FirstOrDefault(g => g.Order == order);
                if (group != null) return group;
                group = new Group { Order = order, Title = title, Status = status, StatusColor = statusColor };
                Groups.Add(group);
                return group;
            }
        }

        private class Group
        {
            public int Order;
            public string Title; // null: rows without a header
            public string Status;
            public Color StatusColor;
            public readonly List<Row> Rows = new List<Row>();
        }

        private class Row
        {
            public string Headline;
            public Color HeadlineColor;
            public string Status; // null: the group's status applies
            public Color StatusColor;
            public readonly List<KeyValuePair<string, Color>> Chips = new List<KeyValuePair<string, Color>>();
            public void Chip(string text) => Chips.Add(new KeyValuePair<string, Color>(text, Color.white));
            public void Chip(string text, Color color) => Chips.Add(new KeyValuePair<string, Color>(text, color));
        }

        internal static void Draw()
        {
            if (!Visible) return;
            // rebuild only on Layout so Layout and Repaint see the same controls
            if (Event.current.type == EventType.Layout && Time.realtimeSinceStartup >= _nextRefresh) Rebuild();
            GUISkin skin = GUI.skin;
            GUI.skin = IMGUIUtils.SolidBackgroundGuiSkin;
            _rect = GUI.Window(WindowId, _rect, WindowFunction, "Asset Import: imports & mesh swaps");
            GUI.skin = skin;
        }

        private static void EnsureGUIStyles()
        {
            if (_title == null) _title = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold };
            if (_chip == null) _chip = new GUIStyle(GUI.skin.box) { margin = new RectOffset(2, 2, 2, 2), padding = new RectOffset(6, 6, 2, 2) };
            if (_wrapTitle == null) _wrapTitle = new GUIStyle(_title) { wordWrap = true };
            if (_wrapChip == null) _wrapChip = new GUIStyle(_chip) { wordWrap = true };
        }

        private static void WindowFunction(int id)
        {
            EnsureGUIStyles();
            Color color = GUI.color;

            GUILayout.BeginHorizontal();
            if (StudioAPI.InsideStudio)
            {
                bool selectedOnly = GUILayout.Toggle(_selectedOnly, " Selected only", GUILayout.Width(150));
                if (selectedOnly != _selectedOnly)
                {
                    _selectedOnly = selectedOnly;
                    _nextRefresh = 0;
                }
            }
            GUILayout.FlexibleSpace();
            GUILayout.Label(_selectedOnly && StudioAPI.InsideStudio ? "Stored (shown):" : "Stored:");
            GUI.color = SizeColor;
            GUILayout.Label(FormatSize(_total), _title);
            GUI.color = color;
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Close", GUILayout.Width(150))) Visible = false;
            GUILayout.EndHorizontal();

            _scroll = GUILayout.BeginScrollView(_scroll, false, true);
            if (Sections.Count == 0)
            {
                GUILayout.FlexibleSpace();
                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUILayout.Label("Nothing imported or swapped.");
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
                GUILayout.FlexibleSpace();
            }
            foreach (Section section in Sections) DrawSection(section, color);
            GUILayout.EndScrollView();

            _rect = IMGUIUtils.DragResizeEatWindow(id, _rect);
        }

        private static void DrawSection(Section section, Color color)
        {
            GUILayout.BeginVertical(GUI.skin.box);

            GUILayout.BeginHorizontal();
            bool expanded = ExpandButton(section.Title, true);
            GUILayout.FlexibleSpace();
            GUILayout.Label(section.Title, _title);
            GUI.color = SizeColor;
            GUILayout.Label(" - " + FormatSize(section.Size), _title);
            GUI.color = color;
            GUILayout.FlexibleSpace();
            GUILayout.Label(Plural(section.Imports, "import") + ", " + Plural(section.Swaps, "swap"));
            GUILayout.EndHorizontal();

            if (expanded)
            {
                GUILayout.Space(4);
                foreach (Group group in section.Groups.OrderBy(g => g.Order)) DrawGroup(section, group, color);
            }

            GUILayout.EndVertical();
            GUILayout.Space(6);
        }

        private static void DrawGroup(Section section, Group group, Color color)
        {
            bool expanded = true;
            if (group.Title != null)
            {
                GUILayout.BeginHorizontal();
                // keyed with the status, so an outfit falls back to its default when it becomes (in)active
                expanded = ExpandButton($"{section.Title}/{group.Title}/{group.Status}", group.Status != "inactive");
                GUILayout.Label(group.Title, _title);
                GUILayout.Label($"({group.Rows.Count})");
                GUILayout.FlexibleSpace();
                if (group.Status != null)
                {
                    GUI.color = group.StatusColor;
                    GUILayout.Label(group.Status, _chip);
                    GUI.color = color;
                }
                GUILayout.EndHorizontal();
            }
            if (expanded)
                foreach (Row row in group.Rows) DrawRow(row, color);
            GUILayout.Space(4);
        }

        /// <summary>
        /// ▼/▶ button that toggles <paramref name="key"/> in <see cref="Expanded"/>, <paramref name="byDefault"/> until clicked.
        /// Returns the state from before a click, so this event draws the controls its layout was made for.
        /// </summary>
        private static bool ExpandButton(string key, bool byDefault)
        {
            if (!Expanded.TryGetValue(key, out bool expanded)) expanded = byDefault;
            if (GUILayout.Button(expanded ? "▼" : "▶", GUILayout.Width(28))) Expanded[key] = !expanded;
            return expanded;
        }

        private static void DrawRow(Row row, Color color)
        {
            GUILayout.BeginVertical(GUI.skin.box);

            GUILayout.BeginHorizontal();
            GUI.color = row.HeadlineColor;
            WrappedLabel(row.Headline, _title, _wrapTitle);
            GUILayout.FlexibleSpace();
            if (row.Status != null)
            {
                GUI.color = row.StatusColor;
                GUILayout.Label(row.Status, _chip);
            }
            GUI.color = color;
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            foreach (KeyValuePair<string, Color> chip in row.Chips)
            {
                GUI.color = chip.Value;
                WrappedLabel(chip.Key, _chip, _wrapChip);
            }
            GUI.color = color;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        /// <summary>
        /// Label at its natural width, wrapping once it would exceed <see cref="MaxLabelWidth"/>.
        /// </summary>
        private static void WrappedLabel(string text, GUIStyle style, GUIStyle wrapStyle)
        {
            var content = new GUIContent(text);
            float width = style.CalcSize(content).x;
            if (width <= MaxLabelWidth) GUILayout.Label(content, style);
            else GUILayout.Label(content, wrapStyle, GUILayout.Width(MaxLabelWidth));
        }

        // ==== data ====

        private static void Rebuild()
        {
            _nextRefresh = Time.realtimeSinceStartup + 1f;
            Sections.Clear();

            if (MakerAPI.InsideAndLoaded)
            {
                ChaControl chaControl = MakerAPI.GetCharacterControl();
                if (chaControl) AddCharacter(chaControl);
            }
            else if (StudioAPI.InsideStudio && Studio.Studio.Instance)
            {
                HashSet<int> selected = _selectedOnly ? new HashSet<int>(StudioAPI.GetSelectedObjects().Select(oci => oci.objectInfo.dicKey)) : null;
                var items = new Section { Title = "Studio items" };
                foreach (KeyValuePair<int, ObjectCtrlInfo> entry in Studio.Studio.Instance.dicObjectCtrl.OrderBy(e => e.Key))
                {
                    if (selected != null && !selected.Contains(entry.Key)) continue;
                    if (entry.Value is OCIChar ociChar) AddCharacter(ociChar.GetChaControl());
                    else AddItem(items, entry.Key, entry.Value);
                }
                if (items.Groups.Count > 0) Sections.Insert(0, items);
            }

            _total = Sections.Sum(s => s.Size);
        }

        private static void AddCharacter(ChaControl chaControl)
        {
            AssetCharaController controller = chaControl ? chaControl.GetComponent<AssetCharaController>() : null;
            if (!controller) return;
            var section = new Section { Title = chaControl.chaFile.parameter.fullname };

            int currentOutfit = chaControl.fileStatus.coordinateType;
            foreach (KeyValuePair<int, Dictionary<int, Asset>> outfit in controller.LoadedObjects.OrderBy(e => e.Key))
            foreach (KeyValuePair<int, Asset> accessory in outfit.Value.OrderBy(e => e.Key))
                AddAssetRow(section, OutfitGroup(section, outfit.Key, currentOutfit), $"Accessory slot {accessory.Key + 1}", accessory.Value);

            foreach (MeshSwapRecord record in controller.MeshSwaps.Records)
            {
                int outfit = OutfitSlot(record.Owner);
                Group group = outfit >= 0 ? OutfitGroup(section, outfit, currentOutfit) : section.Group(int.MaxValue, "Head & body");
                AddSwapRow(section, group, OwnerName(record.Owner), record, chaControl.transform, controller.ExistingSwapper, outfit < 0 || outfit == currentOutfit);
            }

            if (section.Groups.Count > 0) Sections.Add(section);
        }

        private static void AddItem(Section section, int dicKey, ObjectCtrlInfo oci)
        {
            string name = oci.treeNodeObject ? oci.treeNodeObject.textName : $"Object {dicKey}";
            if (AssetSceneController.Assets.TryGetValue(dicKey, out Asset asset))
                AddAssetRow(section, section.Group(0, null), name, asset);

            MeshSwapStore store = AssetSceneController.GetMeshSwaps(dicKey);
            if (store == null) return;
            Transform root = oci.guideObject ? oci.guideObject.transformTarget : null;
            foreach (MeshSwapRecord record in store.Records)
                AddSwapRow(section, section.Group(0, null), name, record, root, AssetSceneController.ExistingSwapper(dicKey), true);
        }

        private static void AddAssetRow(Section section, Group group, string title, Asset asset)
        {
            int size = StoredSize(asset.SourceFile, section, out string fileName, out int extraFiles, out bool shared);
            var row = new Row { Headline = title, HeadlineColor = ImportColor };
            if (fileName != null) row.Chip(fileName);
            else row.Chip("file missing", MissingColor);
            row.Chip($"scale {asset.Scale[0]:0.####}");
            if (asset.HasBones) row.Chip("armature");
            if (asset.PerRendererMaterials) row.Chip("material per renderer");
            row.Chip(FormatSize(size) + (extraFiles > 0 ? $" (+{extraFiles} files)" : "") + (shared ? " (shared)" : ""), SizeColor);
            group.Rows.Add(row);
            section.Imports++;
        }

        /// <param name="showStatus">False inside an inactive outfit, whose header already says so.</param>
        private static void AddSwapRow(Section section, Group group, string title, MeshSwapRecord record, Transform root, MeshSwapper swapper, bool showStatus)
        {
            int size = StoredSize(record.MeshHash, section, out _, out _, out bool shared);
            int originalVertices = record.Original?.VertexCount ?? 0;
            var row = new Row { Headline = title, HeadlineColor = SwapColor };

            string vertices = $"{originalVertices} vertices";
            if (root && !OwnerUtils.IsOwnerActive(root, record.Owner))
            {
                row.Status = "inactive";
                row.StatusColor = InactiveColor;
            }
            else
            {
                Renderer renderer = swapper?.FindRenderer(record);
                if (!renderer)
                {
                    row.Status = "renderer not found";
                    row.StatusColor = WarningColor;
                }
                else if (swapper.IsSwapped(renderer))
                {
                    row.Status = "applied";
                    row.StatusColor = AppliedColor;
                    Mesh mesh = MeshSwapper.GetMesh(renderer);
                    if (mesh) vertices = $"{originalVertices} → {mesh.vertexCount} vertices";
                }
                else
                {
                    row.Status = "not applied";
                    row.StatusColor = WarningColor;
                }
            }

            if (!showStatus) row.Status = null;

            row.Chip(record.RendererPath?.Split('/').Last() ?? "no renderer");
            if (record.OwnerGuid == null) row.Chip("unknown plugin", WarningColor);
            else if (Chainloader.PluginInfos.TryGetValue(record.OwnerGuid, out BepInEx.PluginInfo info)) row.Chip("by " + info.Metadata.Name);
            else row.Chip($"{record.OwnerGuid} (not installed)", MissingColor);
            row.Chip(vertices);
            row.Chip(FormatSize(size) + (shared ? " (shared)" : ""), SizeColor);
            group.Rows.Add(row);
            section.Swaps++;
        }

        /// <summary>
        /// Size of a stored file and its additional files. Only files not yet counted in the section add to its size.
        /// </summary>
        private static int StoredSize(string hash, Section section, out string fileName, out int extraFiles, out bool shared)
        {
            extraFiles = 0;
            shared = false;
            if (!RamCacheUtility.TryGetFileInfo(hash, out fileName, out int size, out List<string> additional)) return 0;
            shared = !section.Counted.Add(hash);
            if (!shared) section.Size += size;
            if (additional == null) return size;
            foreach (string extra in additional)
            {
                if (!RamCacheUtility.TryGetFileInfo(extra, out _, out int extraSize, out _)) continue;
                extraFiles++;
                size += extraSize;
                if (section.Counted.Add(extra)) section.Size += extraSize;
            }
            return size;
        }

        private static Group OutfitGroup(Section section, int outfit, int currentOutfit)
        {
            bool current = outfit == currentOutfit;
            return section.Group(outfit, $"Outfit {outfit + 1}", current ? "active" : "inactive", current ? AppliedColor : InactiveColor);
        }

        private static int OutfitSlot(IOwner owner)
        {
            switch (owner)
            {
                case Owner.Clothing clothing: return clothing.OutfitSlot;
                case Owner.Accessory accessory: return accessory.OutfitSlot;
                default: return -1;
            }
        }

        private static string OwnerName(IOwner owner)
        {
            switch (owner)
            {
                case Owner.Clothing clothing:
                    int kind = (int)clothing.ClothesKind;
                    return kind >= 0 && kind < ClothesNames.Length ? ClothesNames[kind] : clothing.ClothesKind.ToString();
                case Owner.Accessory accessory: return $"Accessory slot {accessory.AccessorySlot + 1}";
                case Owner.Head head: return $"Head ({head.HeadKey})";
                case Owner.Body body: return $"Body ({body.UncensorKey})";
                case Owner.ItemOrBodyOrDefault _: return "Body / item";
                default: return "Unknown";
            }
        }

        private static string Plural(int count, string word) => $"{count} {word}{(count == 1 ? "" : "s")}";

        private static string FormatSize(long bytes) =>
            bytes >= 1024 * 1024 ? $"{bytes / (1024f * 1024f):0.0} MB" : $"{bytes / 1024f:0} KB";
    }
}
