using System.Collections.Concurrent;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Extensions;
using CounterStrikeSharp.API.Modules.Menu;
using CounterStrikeSharp.API.Modules.Utils;
using Newtonsoft.Json.Linq;

namespace WeaponPaints;

// Panorama skin panel. A custom_hud_layout entity per player draws
// panorama/layout/custom_game/matchdesk/skins.vxml (Workshop addon or loose files in the client's
// game\csgo\panorama); the mouse clicks come back through OnCustomHudClicked.
// Without the layout the client draws nothing and the server cannot tell.
// Pictures are CSS classes from econ.vcss, generated with data/panel_icons.json
// by scripts/generate-panel-icons.py from the player's own CS2 files.
public partial class WeaponPaints
{
	private const string PanelLayout = "panorama/layout/custom_game/matchdesk/skins.vxml_c";
	private const int PanelPage = 72; // tiles in the layout, scrolled; more go to pages

	private static readonly string[] PanelTabs = ["all", "knives", "gloves", "pistols", "smg", "rifles", "other", "agents"];
	private static readonly string[] PanelPistols = ["weapon_glock", "weapon_hkp2000", "weapon_usp_silencer", "weapon_p250", "weapon_elite", "weapon_fiveseven", "weapon_cz75a", "weapon_tec9", "weapon_deagle", "weapon_revolver"];
	private static readonly string[] PanelSmg = ["weapon_mac10", "weapon_mp9", "weapon_mp7", "weapon_mp5sd", "weapon_ump45", "weapon_p90", "weapon_bizon"];
	private static readonly string[] PanelRifles = ["weapon_famas", "weapon_galilar", "weapon_ak47", "weapon_m4a1", "weapon_m4a1_silencer", "weapon_sg556", "weapon_aug", "weapon_awp", "weapon_ssg08", "weapon_scar20", "weapon_g3sg1"];
	private static readonly string[] PanelHeavy = ["weapon_nova", "weapon_xm1014", "weapon_mag7", "weapon_sawedoff", "weapon_m249", "weapon_negev", "weapon_taser"];
	private static readonly string[] PanelKnives =
	[
		"weapon_knife", "weapon_knife_karambit", "weapon_bayonet", "weapon_knife_css",
		"weapon_knife_flip", "weapon_knife_gut", "weapon_knife_m9_bayonet", "weapon_knife_tactical",
		"weapon_knife_falchion", "weapon_knife_survival_bowie", "weapon_knife_butterfly", "weapon_knife_push",
		"weapon_knife_cord", "weapon_knife_canis", "weapon_knife_ursus", "weapon_knife_gypsy_jackknife",
		"weapon_knife_outdoor", "weapon_knife_stiletto", "weapon_knife_widowmaker", "weapon_knife_skeleton",
		"weapon_knife_kukri",
	];
	private static readonly string[] Rarities = ["common", "uncommon", "rare", "mythical", "legendary", "ancient", "immortal"];
	private static readonly Dictionary<string, string> RarityNames = new()
	{
		["common"] = "Ширпотреб", ["uncommon"] = "Промышленное", ["rare"] = "Армейское",
		["mythical"] = "Запрещённое", ["legendary"] = "Засекреченное", ["ancient"] = "Тайное", ["immortal"] = "★",
	};
	private static readonly Dictionary<string, string> TabNames = new()
	{
		["all"] = "Всё снаряжение", ["knives"] = "Ножи", ["gloves"] = "Перчатки", ["pistols"] = "Пистолеты",
		["smg"] = "Пистолеты-пулемёты", ["rifles"] = "Винтовки", ["other"] = "Прочее", ["agents"] = "Агенты",
	};

	// Teams: who has it equipped, 1 = CT, 2 = T (the dots on the picture)
	private sealed record PanelTile(string Name, string Sub, string? Icon, string Rarity, bool Selected, Action<CCSPlayerController>? Click, int Teams = 0);

	private static int TeamsWhere(Func<CsTeam, bool> on) =>
		(on(CsTeam.CounterTerrorist) ? 1 : 0) | (on(CsTeam.Terrorist) ? 2 : 0);

	private sealed class PanelState
	{
		public uint Entity; // its handle: index and serial, so a freed index taken by another entity does not match
		public string Tab = "knives";
		public readonly List<(string Kind, string Arg)> Stack = [];
		public int Page;
		public bool ByName;
		public string Status = "";
		public PlayerButtons Prev;
		public List<PanelTile> Tiles = [];
		// what the client already has: write only changes
		public readonly Dictionary<string, string> Vars = new();
		public readonly Dictionary<(string Panel, string Class), bool> Classes = new();
		public readonly string?[] Icons = new string?[PanelPage];
		public readonly string?[] Bars = new string?[PanelPage];
		public string View = "";
		public int Side; // what a choice sets: 0 both sides, 3 CT, 2 T
	}

	private readonly ConcurrentDictionary<int, PanelState> _panels = new();
	// the map's default agent per team (3 = CT, 2 = T), seen on a player or bot without an agent
	private readonly Dictionary<int, string> _mapAgents = new();
	private Dictionary<string, Dictionary<string, (string? Icon, string Rarity, string? Variant)>> _panelIcons = new();

	// a reload forgets the panels it drew: close them on unload, and remove what is left on load
	public override void Unload(bool hotReload)
	{
		foreach (var slot in _panels.Keys.ToList()) ClosePanel(slot);
		base.Unload(hotReload);
	}

	private void RemoveLeftPanels()
	{
		foreach (var entity in Utilities.FindAllEntitiesByDesignerName<CCSCustomHudLayout>("custom_hud_layout"))
		{
			if (!entity.IsValid || entity.Entity?.Name?.StartsWith("wp_panel_") != true) continue;
			foreach (var player in Utilities.GetPlayers())
				if (player is { IsValid: true }) entity.SetInputCaptureEnabled(player, false);
			entity.Remove();
		}
	}

	private void RegisterSkinPanel()
	{
		LoadPanelIcons();
		Server.NextFrame(RemoveLeftPanels);
		RegisterListener<Listeners.OnCustomHudClicked>(OnPanelClicked);
		RegisterListener<Listeners.CheckTransmit>(OnPanelTransmit);
		RegisterListener<Listeners.OnTick>(OnPanelTick);
		RegisterListener<Listeners.OnClientDisconnect>(slot => ClosePanel(slot));
		RegisterListener<Listeners.OnMapStart>(_ =>
		{
			_panels.Clear();
			_mapAgents.Clear();
		});

		AddCommand("css_panel", "Skin panel", (player, _) =>
		{
			if (player == null || !Utility.IsPlayerValid(player)) return;
			if (_panels.ContainsKey(player.Slot)) ClosePanel(player.Slot);
			else if (!SkinChangeBlocked(player)) OpenPanel(player);
		});
	}

	private void LoadPanelIcons()
	{
		var path = Path.Combine(ModuleDirectory, "data", "panel_icons.json");
		try
		{
			var json = JObject.Parse(File.ReadAllText(path));
			_panelIcons = json.Properties().ToDictionary(kind => kind.Name, kind => ((JObject)kind.Value).Properties().ToDictionary(
				item => item.Name,
				item => item.Value is JArray a
					? (a[0].Type == JTokenType.Null ? null : (string?)a[0], (string?)a[1] ?? "common", a.Count > 2 ? (string?)a[2] : null)
					: ((string?)item.Value, "common", null)));
		}
		catch (Exception ex)
		{
			Utility.Log($"Skin panel pictures not loaded ({path}): {ex.Message}");
		}
	}

	private (string? Icon, string Rarity, string? Variant) PanelIcon(string kind, string key) =>
		_panelIcons.TryGetValue(kind, out var map) && map.TryGetValue(key, out var v) ? v : (null, "common", null);

	// ---------- entity ----------

	private CCSCustomHudLayout? PanelEntity(PanelState state)
	{
		var entity = Utilities.GetEntityFromIndex<CCSCustomHudLayout>((int)(state.Entity & 0x7FFF));
		return entity is { IsValid: true } && entity.EntityHandle.Raw == state.Entity ? entity : null;
	}

	// keep: the panel the game removed (a new round cleans the map up), opened again as it was
	private void OpenPanel(CCSPlayerController player, PanelState? keep = null)
	{
		if (player.Pawn.Value?.MovementServices == null) return;
		var entity = Utilities.CreateEntityByName<CCSCustomHudLayout>("custom_hud_layout");
		if (entity == null)
		{
			player.PrintToChat(" Skin panel: custom_hud_layout was not created");
			return;
		}

		entity.StrLayout = PanelLayout;
		using (var kv = new CEntityKeyValues())
		{
			kv.SetString("targetname", $"wp_panel_{player.Slot}");
			kv.SetString("layout_file", PanelLayout);
			entity.DispatchSpawn(kv);
		}

		var state = keep ?? new PanelState();
		state.Entity = entity.EntityHandle.Raw;
		state.Prev = player.Buttons;
		// a new entity has nothing yet: send everything
		state.Vars.Clear();
		state.Classes.Clear();
		Array.Clear(state.Icons);
		Array.Clear(state.Bars);
		state.View = "";
		_panels[player.Slot] = state;
		DrawPanel(player, state, entity);
		entity.SetInputCaptureEnabled(player, true);
	}

	private void ClosePanel(int slot)
	{
		if (!_panels.TryRemove(slot, out var state)) return;
		var entity = PanelEntity(state);
		if (entity == null) return;

		var player = Utilities.GetPlayerFromSlot(slot);
		if (player is { IsValid: true }) entity.SetInputCaptureEnabled(player, false);
		entity.Remove();
	}

	private void OnPanelTransmit(CCheckTransmitInfoList infoList)
	{
		if (_panels.IsEmpty) return;
		foreach (var (info, player) in infoList)
		foreach (var (slot, state) in _panels)
			if ((player == null || player.Slot != slot) && PanelEntity(state) is { } entity)
				info.TransmitEntities.Remove((int)entity.Index);
	}

	// E, R or Esc closes; keys still reach the server while the cursor is on (Esc arrives as Cancel, and the game's own menu opens too)
	private void OnPanelTick()
	{
		if (_panels.IsEmpty) return;
		// warmup or the pause is over: the cursor must not stay on in the round
		if (!SkinChangeAllowed())
		{
			foreach (var slot in _panels.Keys.ToList())
			{
				ClosePanel(slot);
				var owner = Utilities.GetPlayerFromSlot(slot);
				if (owner is { IsValid: true }) owner.Print(SkinChangeClosed);
			}
			return;
		}
		foreach (var (slot, state) in _panels)
		{
			var player = Utilities.GetPlayerFromSlot(slot);
			// the game removed the entity (a new round cleans the map up): open it again where it was,
			// once the player has a pawn again
			if (PanelEntity(state) == null)
			{
				if (player is not { IsValid: true }) _panels.TryRemove(slot, out _);
				else if (player.Pawn.Value?.MovementServices != null && _panels.TryRemove(slot, out _)) OpenPanel(player, state);
				continue;
			}
			if (player is not { IsValid: true } || player.Pawn.Value?.MovementServices == null) continue;
			var buttons = player.Buttons;
			var pressed = buttons & ~state.Prev;
			state.Prev = buttons;
			if ((pressed & (PlayerButtons.Use | PlayerButtons.Reload | PlayerButtons.Cancel)) != 0) ClosePanel(slot);
		}
	}

	// ---------- input ----------

	private void OnPanelClicked(CCSPlayerController player, CCSCustomHudLayout layout, string buttonId)
	{
		if (player is not { IsValid: true } || !_panels.TryGetValue(player.Slot, out var state) || state.Entity != layout.EntityHandle.Raw) return;

		switch (buttonId)
		{
			case "btn_close":
				ClosePanel(player.Slot);
				return;
			case "btn_back":
				if (state.Stack.Count > 0) state.Stack.RemoveAt(state.Stack.Count - 1);
				state.Page = 0;
				state.Status = "";
				break;
			case "btn_prev":
				state.Page = Math.Max(0, state.Page - 1);
				break;
			case "btn_next":
				state.Page++;
				break;
			case "side_both":
			case "side_ct":
			case "side_t":
				state.Side = buttonId switch { "side_ct" => 3, "side_t" => 2, _ => 0 };
				state.Status = "";
				break;
			case "btn_sort":
				state.ByName = !state.ByName;
				state.Page = 0;
				break;
			default:
				if (buttonId.StartsWith("tab_") && PanelTabs.Contains(buttonId[4..]))
				{
					state.Tab = buttonId[4..];
					state.Stack.Clear();
					state.Page = 0;
					state.Status = "";
				}
				else if (buttonId.StartsWith("tile_") && int.TryParse(buttonId[5..], out var n))
				{
					var index = state.Page * PanelPage + n;
					if (n < 0 || n >= PanelPage || index >= state.Tiles.Count) return;
					var depth = state.Stack.Count;
					WithSides(SideTeams(state), () => state.Tiles[index].Click?.Invoke(player));
					// something was chosen inside a weapon or gloves: back to the list above
					if (depth > 0 && state.Stack.Count == depth)
					{
						state.Stack.RemoveAt(depth - 1);
						state.Page = -1;
					}
					// some handlers finish later (gloves sync, knife after its skin): draw again then
					AddTimer(0.4f, () => RedrawPanel(player));
				}
				else return;
				break;
		}

		if (_panels.ContainsKey(player.Slot)) DrawPanel(player, state, layout);
	}

	private void RedrawPanel(CCSPlayerController player)
	{
		if (!player.IsValid || !_panels.TryGetValue(player.Slot, out var state)) return;
		var entity = PanelEntity(state);
		if (entity != null) DrawPanel(player, state, entity);
	}

	private void Open(PanelState state, string kind, string arg)
	{
		state.Stack.Add((kind, arg));
		state.Page = -1; // DrawPanel jumps to the selected item
		state.Status = "";
	}

	// ---------- views ----------

	private (string Crumb, bool Sortable, List<PanelTile> Tiles) PanelView(CCSPlayerController player, PanelState state)
	{
		if (state.Stack.Count > 0)
		{
			var (kind, arg) = state.Stack[^1];
			return kind switch
			{
				// knives and gloves are all one rarity: no sort button, by name
				"weapon" when IsKnife(arg) => (WeaponList.GetValueOrDefault(arg, arg), false, ByName(WeaponSkins(player, state, arg))),
				"weapon" => (WeaponList.GetValueOrDefault(arg, arg), true, Sorted(state, WeaponSkins(player, state, arg))),
				"glove" => (GloveTypeName(arg), false, ByName(GloveSkins(player, state, arg))),
				_ => ("", false, []),
			};
		}

		var tiles = state.Tab switch
		{
			"all" => KnifeTiles(player, state).Concat(GloveTypeTiles(player, state))
				.Concat(WeaponTiles(player, state, PanelPistols)).Concat(WeaponTiles(player, state, PanelSmg))
				.Concat(WeaponTiles(player, state, PanelRifles)).Concat(WeaponTiles(player, state, PanelHeavy)).ToList(),
			"knives" => KnifeTiles(player, state),
			"gloves" => GloveTypeTiles(player, state),
			"pistols" => WeaponTiles(player, state, PanelPistols),
			"smg" => WeaponTiles(player, state, PanelSmg),
			"rifles" => WeaponTiles(player, state, PanelRifles),
			"other" => WeaponTiles(player, state, PanelHeavy),
			"agents" => AgentTiles(player, state),
			_ => [],
		};
		return (TabNames.GetValueOrDefault(state.Tab, ""), false, tiles);
	}

	private List<PanelTile> Sorted(PanelState state, List<PanelTile> tiles, int keepFirst = 0)
	{
		var head = tiles.Take(keepFirst);
		var rest = tiles.Skip(keepFirst);
		rest = state.ByName
			? rest.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
			: rest.OrderByDescending(t => Array.IndexOf(Rarities, t.Rarity)).ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase);
		return head.Concat(rest).ToList();
	}

	private static bool IsKnife(string cls) => cls.StartsWith("weapon_knife") || cls == "weapon_bayonet";

	private static List<PanelTile> ByName(List<PanelTile> tiles) =>
		tiles.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

	// the side shown: CT or T, or for both the player's own
	private CsTeam PanelTeam(CCSPlayerController p) =>
		_panels.TryGetValue(p.Slot, out var st) && st.Side is 2 or 3 ? (CsTeam)st.Side : MenuTeam(p);

	private static CsTeam[] SideTeams(PanelState st) => st.Side switch
	{
		3 => [CsTeam.CounterTerrorist],
		2 => [CsTeam.Terrorist],
		_ => [CsTeam.Terrorist, CsTeam.CounterTerrorist],
	};

	private void WithSides(CsTeam[] teams, Action action)
	{
		_panelTeams = teams;
		try { action(); }
		finally { _panelTeams = null; }
	}

	private int CurrentPaint(CCSPlayerController player, int defindex, CsTeam? team = null) =>
		GPlayerWeaponsInfo.TryGetValue(player.Slot, out var teams) && teams.TryGetValue(team ?? PanelTeam(player), out var weapons) &&
		weapons.TryGetValue(defindex, out var info) ? info.Paint : 0;

	private string CurrentKnife(CCSPlayerController player, CsTeam? team = null) =>
		GPlayersKnife.TryGetValue(player.Slot, out var knives) && knives.TryGetValue(team ?? PanelTeam(player), out var knife) ? knife : "weapon_knife";

	private List<JObject> SkinsOf(string cls) => SkinsList.Where(s => s["weapon_name"]?.ToString() == cls).ToList();

	private static int Defindex(JObject item) => (int?)item["weapon_defindex"] ?? 0;
	private static int Paint(JObject item) => int.TryParse(item["paint"]?.ToString(), out var p) ? p : 0;

	// weapon or knife with the name of its current skin
	private PanelTile WeaponTile(CCSPlayerController player, PanelState state, string cls, bool knifeSelected = false)
	{
		var skins = SkinsOf(cls);
		var defindex = skins.Count > 0 ? Defindex(skins[0]) : 0;
		var paint = defindex == 0 ? 0 : CurrentPaint(player, defindex);
		var current = paint == 0 ? null : skins.FirstOrDefault(s => Paint(s) == paint);
		// the default knife looks different for T
		var baseIcon = cls == "weapon_knife" && PanelTeam(player) == CsTeam.Terrorist ? "weapon_knife_t" : cls;
		var icon = current != null ? PanelIcon("skin", $"{defindex}:{paint}") : (PanelIcon("weapon", baseIcon).Icon, "common", null);
		var isKnife = cls.StartsWith("weapon_knife") || cls == "weapon_bayonet";
		var sub = current != null ? SkinName(current["paint_name"]?.ToString() ?? "")
			: skins.Count > 1 ? $"Скинов: {skins.Count - 1}" : "";
		if (knifeSelected) sub = current != null ? $"Выбран - {sub}" : "Выбран";
		var teams = isKnife ? TeamsWhere(t => CurrentKnife(player, t) == cls) : TeamsWhere(t => defindex != 0 && CurrentPaint(player, defindex, t) != 0);

		return new PanelTile(WeaponList.GetValueOrDefault(cls, cls), sub, icon.Icon, isKnife ? "immortal" : icon.Rarity, knifeSelected, p =>
		{
			if (skins.Count == 0)
			{
				// the default knife has no skins
				if (cls == "weapon_knife") SelectKnife(p, cls);
				return;
			}
			Open(state, "weapon", cls);
		}, teams);
	}

	private List<PanelTile> WeaponTiles(CCSPlayerController player, PanelState state, string[] classes) =>
		Config.Additional.SkinEnabled
			? classes.Where(c => WeaponList.ContainsKey(c)).Select(c => WeaponTile(player, state, c)).ToList()
			: [];

	private List<PanelTile> KnifeTiles(CCSPlayerController player, PanelState state)
	{
		if (!Config.Additional.KnifeEnabled) return [];
		var current = CurrentKnife(player);
		return PanelKnives.Where(k => WeaponList.ContainsKey(k)).Select(k => WeaponTile(player, state, k, k == current)).ToList();
	}

	private List<PanelTile> WeaponSkins(CCSPlayerController player, PanelState state, string cls)
	{
		var isKnife = cls.StartsWith("weapon_knife") || cls == "weapon_bayonet";
		var knifeOn = !isKnife || CurrentKnife(player) == cls;
		var tiles = new List<PanelTile>();
		foreach (var skin in SkinsOf(cls))
		{
			int defindex = Defindex(skin), paint = Paint(skin);
			var label = skin["paint_name"]?.ToString() ?? "";
			var (icon, rarity, variant) = PanelIcon("skin", $"{defindex}:{paint}");
			var selected = knifeOn && CurrentPaint(player, defindex) == paint;
			var name = paint == 0 ? "Стандартный" : SkinName(label);
			var about = variant ?? (skin["legacy_model"]?.ToObject<bool>() == true ? "Классическая модель" : RarityNames.GetValueOrDefault(rarity, ""));
			var sub = selected ? (about.Length > 0 && about != "★" ? $"Выбран · {about}" : "Выбран") : about;
			var teams = TeamsWhere(t => (!isKnife || CurrentKnife(player, t) == cls) && CurrentPaint(player, defindex, t) == paint);
			tiles.Add(new PanelTile(name, sub, icon, rarity, selected, p =>
			{
				if (!Config.Additional.SkinEnabled && !isKnife) return;
				SelectSkin(p, defindex, paint, label);
				var sides = SelectTeams(p);
				if (isKnife && sides.Any(t => CurrentKnife(p, t) != cls))
				{
					// unless another knife was chosen in the meantime
					var before = sides.Select(t => CurrentKnife(p, t)).ToArray();
					AddTimer(0.3f, () =>
					{
						if (p.IsValid && sides.Select(t => CurrentKnife(p, t)).SequenceEqual(before))
							WithSides(sides, () => SelectKnife(p, cls));
					});
				}
				state.Status = $"Выбрано: {label}";
			}, teams));
		}
		return tiles;
	}

	private static string GloveTypeName(string defindex) =>
		GlovesList.FirstOrDefault(g => g["weapon_defindex"]?.ToString() == defindex && Paint(g) != 0)?["paint_name"]?.ToString() is { } n
			? n.Split('|')[0].Trim() : "Перчатки";

	private (int Defindex, int Paint) CurrentGlove(CCSPlayerController player, CsTeam? team = null)
	{
		team ??= PanelTeam(player);
		if (!GPlayersGlove.TryGetValue(player.Slot, out var gloves) || !gloves.TryGetValue(team.Value, out var defindex) || defindex == 0)
			return (0, 0);
		return (defindex, CurrentPaint(player, defindex, team));
	}

	private List<PanelTile> GloveTypeTiles(CCSPlayerController player, PanelState state)
	{
		if (!Config.Additional.GloveEnabled || _panelGlove == null) return [];
		var (curDef, curPaint) = CurrentGlove(player);
		var tiles = new List<PanelTile>();

		var none = GlovesList.FirstOrDefault(g => Paint(g) == 0);
		if (none != null)
		{
			var label = none["paint_name"]?.ToString() ?? "";
			var gloveIcon = PanelIcon("glove", PanelTeam(player) == CsTeam.CounterTerrorist ? "default_ct" : "default_t").Icon;
			tiles.Add(new PanelTile("Стандартные перчатки", curDef == 0 ? "Выбраны" : "", gloveIcon, "common", curDef == 0, p =>
			{
				_panelGlove?.Invoke(p, new ChatMenuOption(label, false, (_, _) => { }));
				_playerWeaponImage.Remove(p.Slot);
				state.Status = "Выбраны стандартные перчатки";
			}, TeamsWhere(t => CurrentGlove(player, t).Defindex == 0)));
		}

		foreach (var group in GlovesList.Where(g => Paint(g) != 0).GroupBy(g => Defindex(g)))
		{
			var defindex = group.Key.ToString();
			var current = curDef == group.Key ? group.FirstOrDefault(g => Paint(g) == curPaint) : null;
			var shown = current ?? group.First();
			var icon = PanelIcon("glove", $"{defindex}:{Paint(shown)}").Icon;
			var sub = current != null ? $"Выбраны - {SkinName(current["paint_name"]?.ToString() ?? "")}" : $"Скинов: {group.Count()}";
			tiles.Add(new PanelTile(GloveTypeName(defindex), sub, icon, "immortal", current != null, _ => Open(state, "glove", defindex),
				TeamsWhere(t => CurrentGlove(player, t).Defindex == group.Key)));
		}
		return tiles;
	}

	private List<PanelTile> GloveSkins(CCSPlayerController player, PanelState state, string defindex)
	{
		var (curDef, curPaint) = CurrentGlove(player);
		return GlovesList.Where(g => g["weapon_defindex"]?.ToString() == defindex && Paint(g) != 0).Select(g =>
		{
			var label = g["paint_name"]?.ToString() ?? "";
			var paint = Paint(g);
			var selected = curDef.ToString() == defindex && curPaint == paint;
			return new PanelTile(SkinName(label), selected ? "Выбраны" : "★", PanelIcon("glove", $"{defindex}:{paint}").Icon, "immortal", selected, p =>
			{
				_panelGlove?.Invoke(p, new ChatMenuOption(label, false, (_, _) => { }));
				_playerWeaponImage.Remove(p.Slot);
				state.Status = $"Выбраны: {label}";
			}, TeamsWhere(t => CurrentGlove(player, t) == (int.Parse(defindex), paint)));
		}).ToList();
	}

	private static bool HasAgent(CCSPlayerController p, int team) =>
		GPlayersAgent.TryGetValue(p.Slot, out var a) && (team == 3 ? a.CT : a.T) is { } m && m != "null" && m.Length > 0;

	// picture of the default agent on this map: CS2 only has a silhouette for "map based"
	private string? MapAgentIcon(int team)
	{
		if (!_mapAgents.ContainsKey(team))
		{
			foreach (var p in Utilities.GetPlayers())
			{
				if (p.TeamNum != team || HasAgent(p, team) || p.PlayerPawn.Value is not { IsValid: true, LifeState: (byte)LifeState_t.LIFE_ALIVE } pawn) continue;
				var model = pawn.CBodyComponent?.SceneNode?.GetSkeletonInstance()?.ModelState.ModelName;
				if (string.IsNullOrEmpty(model)) continue;
				_mapAgents[team] = Path.GetFileNameWithoutExtension(model);
				break;
			}
		}
		return _mapAgents.TryGetValue(team, out var name) ? PanelIcon("character", name).Icon : null;
	}

	// agents of the side picked, or of both sides: each sets its own side
	private List<PanelTile> AgentTiles(CCSPlayerController player, PanelState state)
	{
		if (!Config.Additional.AgentEnabled || _panelAgent == null) return [];
		var tiles = new List<PanelTile>();
		foreach (var team in state.Side is 2 or 3 ? [state.Side] : new[] { 3, 2 })
		{
			var model = GPlayersAgent.TryGetValue(player.Slot, out var agents) ? (team == 3 ? agents.CT : agents.T) : null;
			var side = team == 3 ? "CT" : "T";
			tiles.AddRange(AgentsList.Where(a => (int?)a["team"] == team)
				.OrderBy(a => a["model"]?.ToString() != "null").ThenBy(a => a["agent_name"]?.ToString(), StringComparer.CurrentCultureIgnoreCase)
				.Select(a =>
				{
					var name = a["agent_name"]?.ToString() ?? "";
					var aModel = a["model"]?.ToString() ?? "null";
					var selected = aModel == (model ?? "null");
					var (icon, rarity, _) = PanelIcon("agent", aModel == "null" ? (team == 3 ? "default_ct" : "default_t") : aModel);
					if (aModel == "null") icon = MapAgentIcon(team) ?? icon;
					var bar = name.Split('|');
					var title = aModel == "null" ? $"Стандартный агент {side}" : bar[0].Trim();
					return new PanelTile(title, selected ? "Выбран" : bar.Length > 1 ? bar[1].Trim() : side,
						icon, rarity, selected, p =>
						{
							WithSides([(CsTeam)team], () => _panelAgent?.Invoke(p, new ChatMenuOption(name, false, (_, _) => { })));
							_playerWeaponImage.Remove(p.Slot);
							state.Status = $"Выбран агент {side}: {name}. Сменится при следующем появлении.";
						}, selected ? (team == 3 ? 1 : 2) : 0);
				}));
		}
		return tiles;
	}

	// ---------- drawing ----------

	private static void PanelVar(CCSCustomHudLayout entity, PanelState state, string name, string value)
	{
		if (state.Vars.TryGetValue(name, out var old) && old == value) return;
		state.Vars[name] = value;
		entity.SetDialogVariableString("shell", name, value);
	}

	private static void PanelClass(CCSCustomHudLayout entity, PanelState state, string panel, string cls, bool on)
	{
		if (state.Classes.TryGetValue((panel, cls), out var old) && old == on) return;
		state.Classes[(panel, cls)] = on;
		entity.SetHasClass(panel, cls, on);
	}

	private void DrawPanel(CCSPlayerController player, PanelState state, CCSCustomHudLayout entity)
	{
		var (crumb, sortable, tiles) = PanelView(player, state);
		// one rarity in the list: both orders are the same, no button
		sortable = sortable && tiles.Select(t => t.Rarity).Distinct().Count() > 1;
		state.Tiles = tiles;

		var pages = Math.Max(1, (tiles.Count + PanelPage - 1) / PanelPage);
		if (state.Page < 0)
		{
			var selected = tiles.FindIndex(t => t.Selected);
			state.Page = selected < 0 ? 0 : selected / PanelPage;
		}
		state.Page = Math.Clamp(state.Page, 0, pages - 1);

		foreach (var tab in PanelTabs) PanelClass(entity, state, "tab_" + tab, "on", tab == state.Tab);
		PanelClass(entity, state, "side_both", "on", state.Side == 0);
		PanelClass(entity, state, "side_ct", "on", state.Side == 3);
		PanelClass(entity, state, "side_t", "on", state.Side == 2);
		PanelClass(entity, state, "btn_back", "hidden", state.Stack.Count == 0);
		PanelClass(entity, state, "btn_sort", "hidden", !sortable);
		PanelClass(entity, state, "btn_prev", "hidden", pages < 2);
		PanelClass(entity, state, "btn_next", "hidden", pages < 2);
		PanelClass(entity, state, "page", "hidden", pages < 2);

		PanelVar(entity, state, "crumb", state.Stack.Count > 0 ? $"{TabNames.GetValueOrDefault(state.Tab, "")}  ›  {crumb}" : crumb);
		PanelVar(entity, state, "sort", state.ByName ? "ПО НАЗВАНИЮ" : "ПО РЕДКОСТИ");
		PanelVar(entity, state, "page", $"{state.Page + 1} / {pages}");
		var status = state.Status.Length > 0 ? state.Status : tiles.Count == 0 ? "Здесь пока пусто." : "";
		PanelVar(entity, state, "status", status);
		PanelClass(entity, state, "status", "hidden", status.Length == 0);

		// another list or page: back to the top of the scroll
		var view = $"{state.Tab}/{string.Join("/", state.Stack)}/{state.Page}" + (state.Tab == "agents" ? $"/{state.Side}" : "");
		if (view != state.View)
		{
			state.View = view;
			if (state.Vars.Count > 0)
			{
				PanelClass(entity, state, "shell", "rewind", true);
				AddTimer(0.1f, () =>
				{
					// a newer list keeps it until its own timer
					if (_panels.TryGetValue(player.Slot, out var s2) && s2 == state && state.View == view && PanelEntity(state) is { } e)
						PanelClass(e, state, "shell", "rewind", false);
				});
			}
		}

		for (var i = 0; i < PanelPage; i++)
		{
			var tile = $"tile_{i}";
			var index = state.Page * PanelPage + i;
			var t = index < tiles.Count ? tiles[index] : null;

			PanelClass(entity, state, tile, "hidden", t == null);
			PanelClass(entity, state, tile, "selected", t?.Selected == true);
			PanelClass(entity, state, tile + "_ct", "hidden", ((t?.Teams ?? 0) & 1) == 0);
			PanelClass(entity, state, tile + "_t", "hidden", ((t?.Teams ?? 0) & 2) == 0);
			PanelVar(entity, state, tile, t?.Name ?? "");
			PanelVar(entity, state, tile + "_sub", t?.Sub ?? "");

			var icon = t?.Icon;
			if (state.Icons[i] != icon)
			{
				if (state.Icons[i] != null) entity.SetHasClass(tile + "_icon", state.Icons[i]!, false);
				if (icon != null) entity.SetHasClass(tile + "_icon", icon, true);
				state.Icons[i] = icon;
			}

			var bar = t == null ? null : "r-" + t.Rarity;
			if (state.Bars[i] != bar)
			{
				if (state.Bars[i] != null) entity.SetHasClass(tile + "_bar", state.Bars[i]!, false);
				if (bar != null) entity.SetHasClass(tile + "_bar", bar, true);
				state.Bars[i] = bar;
			}
		}
	}
}
