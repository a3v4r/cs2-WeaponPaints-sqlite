using System.Collections.Concurrent;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Menu;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using Newtonsoft.Json.Linq;

namespace WeaponPaints;

public partial class WeaponPaints
{
	// !ws: weapon list, then skins of one weapon
	private IMenu? _weaponSelectionMenu;
	private Action<CCSPlayerController, string>? _openWeaponSkins;
	// item handlers of the menus, used by the skin panel (SkinPanel.cs)
	private Action<CCSPlayerController?, ChatMenuOption>? _panelGlove, _panelAgent;

	// spectators edit both teams, shown as T
	private static CsTeam MenuTeam(CCSPlayerController player) => player.TeamNum < 2 ? CsTeam.Terrorist : player.Team;

	// sides the skin panel picked (CT, T or both) for the choice it is making; null for the menus
	private CsTeam[]? _panelTeams;

	// skins change only in warmup or a pause (tactical, technical, admin's), not in a round, its freeze time
	// or the end of one; modes without rounds (deathmatch, arms race) have no such limit
	private CCSGameRulesProxy? _rulesProxy;

	private bool SkinChangeAllowed()
	{
		if (ConVar.Find("game_type")?.GetPrimitiveValue<int>() is not 0) return true;
		if (_rulesProxy is not { IsValid: true })
			_rulesProxy = Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault();
		if (_rulesProxy?.GameRules is not { } rules) return true;
		return rules.WarmupPeriod || rules.MatchWaitingForResume || rules.TechnicalTimeOut
		       || rules.TerroristTimeOutActive || rules.CTTimeOutActive;
	}

	private const string SkinChangeClosed = "Скины меняются только на разминке и в паузах.";

	private bool SkinChangeBlocked(CCSPlayerController player)
	{
		if (SkinChangeAllowed()) return false;
		player.Print(SkinChangeClosed);
		return true;
	}

	private CsTeam[] SelectTeams(CCSPlayerController player) =>
		_panelTeams ?? (player.TeamNum < 2 ? [CsTeam.Terrorist, CsTeam.CounterTerrorist] : [player.Team]);

	private static string? DefaultImage(string className) =>
		SkinsList.FirstOrDefault(s => s["weapon_name"]?.ToString() == className && s["paint"]?.ToString() == "0")?["image"]?.ToString();

	// "AK-47 | Redline" -> "Redline"
	private static string SkinName(string paintName)
	{
		var bar = paintName.IndexOf('|');
		return bar > 0 ? paintName[(bar + 1)..].Trim() : paintName.Trim();
	}

	private void OnCommandRefresh(CCSPlayerController? player, CommandInfo command)
	{
		if (!Config.Additional.CommandWpEnabled || !Config.Additional.SkinEnabled || !_gBCommandsAllowed) return;
		if (!Utility.IsPlayerValid(player)) return;

		if (player == null || !player.IsValid || player.UserId == null || player.IsBot) return;

		PlayerInfo? playerInfo = new PlayerInfo
		{
			UserId = player.UserId,
			Slot = player.Slot,
			Index = (int)player.Index,
			SteamId = player?.SteamID.ToString(),
			Name = player?.PlayerName,
			IpAddress = player?.IpAddress?.Split(":")[0]
		};

		try
		{
			if (player != null && !CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime) ||
			    player != null && DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow))
			{
				CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);

				if (WeaponSync != null)
				{
					_ = Task.Run(async () => await WeaponSync.GetPlayerData(playerInfo));

					GivePlayerGloves(player);
					RefreshWeapons(player);
					GivePlayerAgent(player);
					GivePlayerMusicKit(player);
					AddTimer(0.15f, () => GivePlayerPin(player));
				}

				if (!string.IsNullOrEmpty(Localizer["wp_command_refresh_done"]))
				{
					player.Print(Localizer["wp_command_refresh_done"]);
				}
				return;
			}
			if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
			{
				player!.Print(Localizer["wp_command_cooldown"]);
			}
		}
		catch (Exception) { }
	}

	private void OnCommandWS(CCSPlayerController? player, CommandInfo command)
	{
		if (!Config.Additional.SkinEnabled) return;
		if (!Utility.IsPlayerValid(player)) return;

		if (_weaponSelectionMenu is ScreenMenu && _openWeaponSkins != null)
		{
			var weapon = player!.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
			if (weapon is { IsValid: true } &&
			    WeaponDefindex.TryGetValue(weapon.AttributeManager.Item.ItemDefinitionIndex, out var className) &&
			    WeaponList.TryGetValue(className, out var weaponName))
				_openWeaponSkins(player, weaponName);
			else
				_weaponSelectionMenu.Open(player);
			return;
		}

		var website = ShownSiteAddress();
		if (website != null && !string.IsNullOrEmpty(Localizer["wp_info_website"]))
		{
			player!.Print(Localizer["wp_info_website", website]);
		}
		if (!string.IsNullOrEmpty(Localizer["wp_info_refresh"]))
		{
			player!.Print(Localizer["wp_info_refresh"]);
		}

		if (Config.Additional.GloveEnabled)
			if (!string.IsNullOrEmpty(Localizer["wp_info_glove"]))
			{
				player!.Print(Localizer["wp_info_glove"]);
			}

		if (Config.Additional.AgentEnabled)
			if (!string.IsNullOrEmpty(Localizer["wp_info_agent"]))
			{
				player!.Print(Localizer["wp_info_agent"]);
			}

		if (Config.Additional.MusicEnabled)
			if (!string.IsNullOrEmpty(Localizer["wp_info_music"]))
			{
				player!.Print(Localizer["wp_info_music"]);
			}
		
		if (Config.Additional.PinsEnabled)
			if (!string.IsNullOrEmpty(Localizer["wp_info_pin"]))
			{
				player!.Print(Localizer["wp_info_pin"]);
			}

		if (!Config.Additional.KnifeEnabled) return;
		if (!string.IsNullOrEmpty(Localizer["wp_info_knife"]))
		{
			player!.Print(Localizer["wp_info_knife"]);
		}
	}

	private void RegisterCommands()
	{
		_config.Additional.CommandStattrak.ForEach(c =>
		{
			AddCommand($"css_{c}", "Stattrak toggle", (player, info) =>
			{
				if (!Utility.IsPlayerValid(player)) return;

				OnCommandStattrak(player, info);
			});
		});

		_config.Additional.CommandSkin.ForEach(c =>
		{
			AddCommand($"css_{c}", "Skins info", (player, info) =>
			{
				if (!Utility.IsPlayerValid(player)) return;
				OnCommandWS(player, info);
			});
		});
			
		_config.Additional.CommandRefresh.ForEach(c =>
		{
			AddCommand($"css_{c}", "Skins refresh", (player, info) =>
			{
				if (!Utility.IsPlayerValid(player)) return;
				OnCommandRefresh(player, info);
			});
		});

		if (Config.Additional.CommandKillEnabled)
		{
			_config.Additional.CommandKill.ForEach(c =>
			{
				AddCommand($"css_{c}", "kill yourself", (player, _) =>
				{
					if (player == null || !Utility.IsPlayerValid(player) || player.PlayerPawn.Value == null || !player.PlayerPawn.IsValid) return;

					player.PlayerPawn.Value.CommitSuicide(true, false);
				});
			});
		}
	}

	private void OnCommandStattrak(CCSPlayerController? player, CommandInfo commandInfo)
	{
		if (player == null || !player.IsValid) return;
		
		var weapon = player.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
		
		if (weapon == null || !weapon.IsValid)
			return;

		if (!HasChangedPaint(player, weapon.AttributeManager.Item.ItemDefinitionIndex, out var weaponInfo) || weaponInfo == null)
			return;
		
		weaponInfo.StatTrak = !weaponInfo.StatTrak;
		RefreshWeapons(player);

		if (!string.IsNullOrEmpty(Localizer["wp_stattrak_action"]))
		{
			player.Print(Localizer["wp_stattrak_action"]);
		}
	}

	// knife menu and skin panel
	private void SelectKnife(CCSPlayerController player, string knifeKey)
	{
		if (!Utility.IsPlayerValid(player) || SkinChangeBlocked(player)) return;

		var playerKnives = GPlayersKnife.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, string>());
		var teamsToCheck = SelectTeams(player);
		
		var knifeName = WeaponList.GetValueOrDefault(knifeKey, knifeKey);
		if (!string.IsNullOrEmpty(Localizer["wp_knife_menu_select"]))
		{
			player.Print(Localizer["wp_knife_menu_select", knifeName]);
		}

		if (!string.IsNullOrEmpty(Localizer["wp_knife_menu_kill"]) && Config.Additional.CommandKillEnabled)
		{
			player.Print(Localizer["wp_knife_menu_kill"]);
		}

		PlayerInfo playerInfo = new PlayerInfo
		{
			UserId = player.UserId,
			Slot = player.Slot,
			Index = (int)player.Index,
			SteamId = player.SteamID.ToString(),
			Name = player.PlayerName,
			IpAddress = player.IpAddress?.Split(":")[0]
		};
		
		foreach (var team in teamsToCheck)
		{
			// Attempt to get the existing knives
			playerKnives[team] = knifeKey;
		}
		
		// the panel may change only the other side: then the weapons in hand stay as they are
		if (_gBCommandsAllowed && teamsToCheck.Contains(player.Team) && (LifeState_t)player.LifeState == LifeState_t.LIFE_ALIVE)
			RefreshWeapons(player);

		if (WeaponSync != null)
			_ = Task.Run(async () => await WeaponSync.SyncKnifeToDatabase(playerInfo, knifeKey, teamsToCheck));
	}

	private void SetupKnifeMenu()
	{
		if (!Config.Additional.KnifeEnabled || !_gBCommandsAllowed) return;

		var knivesOnly = WeaponList
			.Where(pair => pair.Key.StartsWith("weapon_knife") || pair.Key.StartsWith("weapon_bayonet"))
			.ToDictionary(pair => pair.Key, pair => pair.Value);

		var giveItemMenu = Utility.CreateMenu(Localizer["wp_knife_menu_title"]);
			
		var handleGive = (CCSPlayerController player, ChatMenuOption option) =>
		{
			if (!Utility.IsPlayerValid(player)) return;

			var knifeKey = knivesOnly.FirstOrDefault(x => x.Value == option.Text).Key;
			if (string.IsNullOrEmpty(knifeKey)) return;
			SelectKnife(player, knifeKey);
		};
		foreach (var knifePair in knivesOnly)
		{
			Utility.AddOption(giveItemMenu, knifePair.Value, handleGive, image: DefaultImage(knifePair.Key));
		}
		Utility.SetCurrent(giveItemMenu, player =>
			GPlayersKnife.TryGetValue(player.Slot, out var knives) && knives.TryGetValue(MenuTeam(player), out var knife) &&
			knivesOnly.TryGetValue(knife, out var knifeName) ? knifeName : null);
		_config.Additional.CommandKnife.ForEach(c =>
		{
			AddCommand($"css_{c}", "Knife Menu", (player, _) =>
			{
				if (giveItemMenu == null) return;
				if (!Utility.IsPlayerValid(player) || !_gBCommandsAllowed) return;

				if (player == null || player.UserId == null) return;

				if (!CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime) ||
				    DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow))
				{
					CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
					giveItemMenu.PostSelectAction = PostSelectAction.Close;
					
					giveItemMenu.Open(player);

					return;
				}
				if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
				{
					player.Print(Localizer["wp_command_cooldown"]);
				}
			});
		});
	}

	// skins menu and skin panel; saved even while dead, applied now if alive
	private void SelectSkin(CCSPlayerController p, int weaponDefIndex, int paintId, string label)
	{
		if (!Utility.IsPlayerValid(p) || SkinChangeBlocked(p)) return;

		p.Print(Localizer["wp_skin_menu_select", label]);
		var playerSkins = GPlayerWeaponsInfo.GetOrAdd(p.Slot, new ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>());

		var teamsToCheck = SelectTeams(p);

		foreach (var team in teamsToCheck)
		{
			var teamWeapons = playerSkins.GetOrAdd(team, _ => new ConcurrentDictionary<int, WeaponInfo>());
			var value = teamWeapons.GetOrAdd(weaponDefIndex, _ => new WeaponInfo());
			value.Paint = paintId;
			value.Wear = 0.01f;
			value.Seed = 0;
		}

		var playerInfo = new PlayerInfo
		{
			UserId = p.UserId,
			Slot = p.Slot,
			Index = (int)p.Index,
			SteamId = p.SteamID.ToString(),
			Name = p.PlayerName,
			IpAddress = p.IpAddress?.Split(":")[0]
		};

		if (_gBCommandsAllowed && teamsToCheck.Contains(p.Team) && (LifeState_t)p.LifeState == LifeState_t.LIFE_ALIVE)
			RefreshWeapons(p);

		if (WeaponSync == null) return;
		try
		{
			_ = Task.Run(async () => await WeaponSync.SyncWeaponPaintsToDatabase(playerInfo));
		}
		catch (Exception ex)
		{
			Utility.Log($"Error syncing weapon paints: {ex.Message}");
		}
	}

	private void SetupSkinsMenu()
	{
		// var classNamesByWeapon = WeaponList.ToDictionary(kvp => kvp.Value, kvp => kvp.Key);
		var classNamesByWeapon = WeaponList
			.Except([new KeyValuePair<string, string>("weapon_knife", "Default Knife")])
			.ToDictionary(kvp => kvp.Value, kvp => kvp.Key);

		var weaponSelectionMenu = Utility.CreateMenu(Localizer["wp_skin_menu_weapon_title"]);

		// Function to handle skin selection for a specific weapon
		var handleWeaponSelection = (CCSPlayerController? player, ChatMenuOption option) =>
		{
			if (!Utility.IsPlayerValid(player)) return;

			var selectedWeapon = option.Text;

			if (!classNamesByWeapon.TryGetValue(selectedWeapon, out var selectedWeaponClassname)) return;
			var skinsForSelectedWeapon = SkinsList.Where(skin =>
				skin.TryGetValue("weapon_name", out var weaponName) &&
				weaponName?.ToString() == selectedWeaponClassname
			)?.ToList();

			var skinSubMenu = Utility.CreateMenu(Localizer["wp_skin_menu_skin_title", selectedWeapon]);

			// Function to handle skin selection for the chosen weapon
			var handleSkinSelection = (CCSPlayerController p, ChatMenuOption opt) =>
			{
				if (!Utility.IsPlayerValid(p)) return;

				var firstSkin = SkinsList.FirstOrDefault(skin =>
				{
					if (skin.TryGetValue("weapon_name", out var weaponName))
					{
						return weaponName?.ToString() == selectedWeaponClassname;
					}
					return false;
				});

				var selectedSkin = opt.Text;
				var selectedPaintId = selectedSkin[(selectedSkin.LastIndexOf('(') + 1)..].Trim(')');

				if (firstSkin == null ||
				    !firstSkin.TryGetValue("weapon_defindex", out var weaponDefIndexObj) ||
				    !int.TryParse(weaponDefIndexObj.ToString(), out var weaponDefIndex) ||
				    !int.TryParse(selectedPaintId, out var paintId)) return;
				{
					if (Config.Additional.ShowSkinImage)
					{
						var foundSkin = SkinsList.FirstOrDefault(skin =>
							((int?)skin["weapon_defindex"] ?? 0) == weaponDefIndex &&
							((int?)skin["paint"] ?? 0) == paintId &&
							skin["image"] != null
						);
						var image = foundSkin?["image"]?.ToString() ?? "";
						_playerWeaponImage[p.Slot] = image;
						AddTimer(2.0f, () => _playerWeaponImage.Remove(p.Slot), TimerFlags.STOP_ON_MAPCHANGE);
					}

					SelectSkin(p, weaponDefIndex, paintId, selectedSkin);
				}
			};

			// Add skin options to the submenu for the selected weapon
			if (skinsForSelectedWeapon != null)
			{
				foreach (var skin in skinsForSelectedWeapon)
				{
					if (!skin.TryGetValue("paint_name", out var paintNameObj) ||
					    !skin.TryGetValue("paint", out var paintObj)) continue;
					var paintName = paintNameObj?.ToString();
					var paint = paintObj?.ToString();

					if (!string.IsNullOrEmpty(paintName) && !string.IsNullOrEmpty(paint))
					{
						Utility.AddOption(skinSubMenu, $"{paintName} ({paint})", handleSkinSelection,
							display: SkinName(paintName), image: skin["image"]?.ToString());
					}
				}

				var weaponDefIndex = (int?)skinsForSelectedWeapon.FirstOrDefault()?["weapon_defindex"] ?? 0;
				Utility.SetCurrent(skinSubMenu, p =>
				{
					if (!GPlayerWeaponsInfo.TryGetValue(p.Slot, out var teams) ||
					    !teams.TryGetValue(MenuTeam(p), out var weapons) ||
					    !weapons.TryGetValue(weaponDefIndex, out var info)) return null;
					var saved = skinsForSelectedWeapon.FirstOrDefault(s => s["paint"]?.ToString() == info.Paint.ToString());
					return saved == null ? null : $"{saved["paint_name"]} ({saved["paint"]})";
				});
			}
			if (player != null && Utility.IsPlayerValid(player))
				skinSubMenu?.Open(player);
		};

		// Add weapon options to the weapon selection menu
		foreach (var (className, weaponName) in WeaponList.Where(kvp => kvp.Key != "weapon_knife"))
		{
			Utility.AddOption(weaponSelectionMenu, weaponName, handleWeaponSelection, image: DefaultImage(className));
		}
		_weaponSelectionMenu = weaponSelectionMenu;
		_openWeaponSkins = (player, weaponName) => handleWeaponSelection(player, new ChatMenuOption(weaponName, false, handleWeaponSelection));
		// Command to open the weapon selection menu for players
			
		_config.Additional.CommandSkinSelection.ForEach(c =>
		{
			AddCommand($"css_{c}", "Skins selection menu", (player, _) =>
			{
				if (!Utility.IsPlayerValid(player)) return;

				if (player == null || player.UserId == null) return;

				if (!CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime) ||
				    DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow))
				{
					CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
					weaponSelectionMenu?.Open(player);
					return;
				}
				if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
				{
					player.Print(Localizer["wp_command_cooldown"]);
				}
			});
		});
	}

	private void SetupGlovesMenu()
	{
		var glovesSelectionMenu = Utility.CreateMenu(Localizer["wp_glove_menu_title"]);
		if (glovesSelectionMenu == null) return;
		glovesSelectionMenu.PostSelectAction = PostSelectAction.Close;
			
		var handleGloveSelection = (CCSPlayerController? player, ChatMenuOption option) =>
		{
			if (!Utility.IsPlayerValid(player) || player is null || SkinChangeBlocked(player)) return;

			var selectedPaintName = option.Text;
			
			var playerGloves = GPlayersGlove.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, ushort>());
			var teamsToCheck = SelectTeams(player);

			var selectedGlove = GlovesList.FirstOrDefault(g => g.ContainsKey("paint_name") && g["paint_name"]?.ToString() == selectedPaintName);
			var image = selectedGlove?["image"]?.ToString() ?? "";
			if (selectedGlove == null ||
			    !selectedGlove.ContainsKey("weapon_defindex") ||
			    !selectedGlove.ContainsKey("paint") ||
			    !int.TryParse(selectedGlove["weapon_defindex"]?.ToString(), out var weaponDefindex) ||
			    !int.TryParse(selectedGlove["paint"]?.ToString(), out var paint)) return;
			if (Config.Additional.ShowSkinImage)
			{
				_playerWeaponImage[player.Slot] = image;
				AddTimer(2.0f, () => _playerWeaponImage.Remove(player.Slot), CounterStrikeSharp.API.Modules.Timers.TimerFlags.STOP_ON_MAPCHANGE);
			}

			PlayerInfo playerInfo = new PlayerInfo
			{
				UserId = player.UserId,
				Slot = player.Slot,
				Index = (int)player.Index,
				SteamId = player.SteamID.ToString(),
				Name = player.PlayerName,
				IpAddress = player.IpAddress?.Split(":")[0]
			};

			if (paint != 0)
			{
				// Ensure that player weapons info exists for the player
				if (!GPlayerWeaponsInfo.ContainsKey(player.Slot))
				{
					GPlayerWeaponsInfo[player.Slot] = new ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>();
				}

				// Ensure teams are initialized
				foreach (var team in teamsToCheck)
				{
					if (!GPlayerWeaponsInfo[player.Slot].ContainsKey(team))
					{
						GPlayerWeaponsInfo[player.Slot][team] = new ConcurrentDictionary<int, WeaponInfo>();
					}

					// Update the glove for the player in the specified team
					playerGloves[team] = (ushort)weaponDefindex;

					// the paint now, not after the database answers: the gloves are given and the panel redrawn before that
					var gloveInfo = GPlayerWeaponsInfo[player.Slot][team].GetOrAdd(weaponDefindex, _ => new WeaponInfo());
					gloveInfo.Paint = paint;
					gloveInfo.Wear = 0.00f;
					gloveInfo.Seed = 0;
				}
			}
			else if (_panelTeams != null)
			{
				// the skin panel: default gloves only on the sides it picked
				foreach (var team in teamsToCheck) playerGloves.TryRemove(team, out _);
			}
			else
			{
				GPlayersGlove.TryRemove(player.Slot, out _);
			}

			if (WeaponSync == null) return;

			_ = Task.Run(async () =>
			{
				// Sync glove to database for all teams
				foreach (var team in teamsToCheck)
				{
					await WeaponSync.SyncGloveToDatabase(playerInfo, (ushort)weaponDefindex, teamsToCheck);
        
					// Check if the weapon info exists for the glove
					if (!GPlayerWeaponsInfo[playerInfo.Slot][team].TryGetValue(weaponDefindex, out var value))
					{
						value = new WeaponInfo();
						GPlayerWeaponsInfo[playerInfo.Slot][team][weaponDefindex] = value;
					}

					// Update weapon info
					value.Paint = paint;
					value.Wear = 0.00f;
					value.Seed = 0;

					// Sync weapon paints to database
					await WeaponSync.SyncWeaponPaintsToDatabase(playerInfo);
				}
			});
				
			if (!teamsToCheck.Contains(player.Team)) return;
			AddTimer(0.1f, () => GivePlayerGloves(player));
			AddTimer(0.25f, () => GivePlayerGloves(player));
		};
		_panelGlove = handleGloveSelection;

		// Add weapon options to the weapon selection menu
		foreach (var glove in GlovesList)
		{
			var paintName = glove["paint_name"]?.ToString() ?? "";
			if (paintName.Length > 0)
				Utility.AddOption(glovesSelectionMenu, paintName, handleGloveSelection, image: glove["image"]?.ToString());
		}
		Utility.SetCurrent(glovesSelectionMenu, player =>
		{
			var team = MenuTeam(player);
			if (!GPlayersGlove.TryGetValue(player.Slot, out var gloves) || !gloves.TryGetValue(team, out var gloveDef) || gloveDef == 0)
				return GlovesList.FirstOrDefault()?["paint_name"]?.ToString();
			var paint = GPlayerWeaponsInfo.TryGetValue(player.Slot, out var teams) && teams.TryGetValue(team, out var weapons) &&
			            weapons.TryGetValue(gloveDef, out var info) ? info.Paint : -1;
			return GlovesList.FirstOrDefault(g => g["weapon_defindex"]?.ToString() == gloveDef.ToString() && g["paint"]?.ToString() == paint.ToString())?["paint_name"]?.ToString();
		});

		// Command to open the weapon selection menu for players
		_config.Additional.CommandGlove.ForEach(c =>
		{
			AddCommand($"css_{c}", "Gloves selection menu", (player, info) =>
			{
				if (!Utility.IsPlayerValid(player) || !_gBCommandsAllowed) return;

				if (player == null || player.UserId == null) return;

				if (!CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime) ||
				    DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow))
				{
					CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
					glovesSelectionMenu?.Open(player);
					return;
				}
				if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
				{
					player.Print(Localizer["wp_command_cooldown"]);
				}
			});
		});
	}

	private void SetupAgentsMenu()
	{
		var handleAgentSelection = (CCSPlayerController? player, ChatMenuOption option) =>
		{
			if (!Utility.IsPlayerValid(player) || player is null || SkinChangeBlocked(player)) return;

			var selectedPaintName = option.Text;
			// the skin panel may pick an agent for the other side
			var agentTeam = _panelTeams is [var only] ? (int)only : player.TeamNum;
			var selectedAgent = AgentsList.FirstOrDefault(g =>
				g.ContainsKey("agent_name") &&
				g["agent_name"] != null && g["agent_name"]!.ToString() == selectedPaintName &&
				g["team"] != null && (int)(g["team"]!) == agentTeam);

			if (selectedAgent == null) return;

			if (
				selectedAgent.ContainsKey("model")
			)
			{
				PlayerInfo playerInfo = new PlayerInfo
				{
					UserId = player.UserId,
					Slot = player.Slot,
					Index = (int)player.Index,
					SteamId = player.SteamID.ToString(),
					Name = player.PlayerName,
					IpAddress = player.IpAddress?.Split(":")[0]
				};

				if (Config.Additional.ShowSkinImage)
				{
					var image = selectedAgent["image"]?.ToString() ?? "";
					_playerWeaponImage[player.Slot] = image;
					AddTimer(2.0f, () => _playerWeaponImage.Remove(player.Slot), CounterStrikeSharp.API.Modules.Timers.TimerFlags.STOP_ON_MAPCHANGE);
				}

				if (!string.IsNullOrEmpty(Localizer["wp_agent_menu_select"]))
				{
					player.Print(Localizer["wp_agent_menu_select", selectedPaintName]);
				}

				if (agentTeam == 3)
				{
					GPlayersAgent.AddOrUpdate(player.Slot,
						key => (selectedAgent["model"]!.ToString().Equals("null") ? null : selectedAgent["model"]!.ToString(), null),
						(key, oldValue) => (selectedAgent["model"]!.ToString().Equals("null") ? null : selectedAgent["model"]!.ToString(), oldValue.T));
				}
				else
				{
					GPlayersAgent.AddOrUpdate(player.Slot,
						key => (null, selectedAgent["model"]!.ToString().Equals("null") ? null : selectedAgent["model"]!.ToString()),
						(key, oldValue) => (oldValue.CT, selectedAgent["model"]!.ToString().Equals("null") ? null : selectedAgent["model"]!.ToString())
					);
				}

				if (WeaponSync != null)
				{
					_ = Task.Run(async () =>
					{
						await WeaponSync.SyncAgentToDatabase(playerInfo);
					});
				}
			};
		};
		_panelAgent = handleAgentSelection;

		// Command to open the weapon selection menu for players
		_config.Additional.CommandAgent.ForEach(c =>
		{
			AddCommand($"css_{c}", "Agents selection menu", (player, info) =>
			{
				if (!Utility.IsPlayerValid(player) || !_gBCommandsAllowed) return;

				if (player == null || player.UserId == null) return;

				if (!CommandsCooldown.TryGetValue(player.Slot, out DateTime cooldownEndTime) ||
				    DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow))
				{
					var agentsSelectionMenu = Utility.CreateMenu(Localizer["wp_agent_menu_title"]);
					if (agentsSelectionMenu == null) return;
					agentsSelectionMenu.PostSelectAction = PostSelectAction.Close;

					var filteredAgents = AgentsList.Where(agentObject =>
					{
						if (agentObject["team"]?.Value<int>() is { } teamNum)
						{
							return teamNum == player.TeamNum;
						}
						else
						{
							return false;
						}
					});

					// Add weapon options to the weapon selection menu

					foreach (var agentObject in filteredAgents)
					{
						var paintName = agentObject["agent_name"]?.ToString() ?? "";

						if (paintName.Length > 0)
							Utility.AddOption(agentsSelectionMenu, paintName, handleAgentSelection, image: agentObject["image"]?.ToString());
					}
					Utility.SetCurrent(agentsSelectionMenu, p =>
					{
						var model = GPlayersAgent.TryGetValue(p.Slot, out var agents) ? (p.TeamNum == 3 ? agents.CT : agents.T) : null;
						return AgentsList.FirstOrDefault(a => a["team"]?.ToString() == p.TeamNum.ToString() &&
						                                      a["model"]?.ToString() == (model ?? "null"))?["agent_name"]?.ToString();
					});

					CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
					agentsSelectionMenu.Open(player);
					return;
				}
				if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
				{
					player.Print(Localizer["wp_command_cooldown"]);
				}
			});
		}); 
	}

	private void SetupMusicMenu()
	{
		var musicSelectionMenu = Utility.CreateMenu(Localizer["wp_music_menu_title"]);
		if (musicSelectionMenu == null) return;
		musicSelectionMenu.PostSelectAction = PostSelectAction.Close;

		var handleMusicSelection = (CCSPlayerController? player, ChatMenuOption option) =>
		{
			if (!Utility.IsPlayerValid(player) || player is null) return;

			var selectedPaintName = option.Text;
			
			var playerMusic = GPlayersMusic.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, ushort>());
			var teamsToCheck = player.TeamNum < 2 
				? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } 
				: [player.Team];  // Corrected array initializer

			var selectedMusic = MusicList.FirstOrDefault(g => g.ContainsKey("name") && g["name"]?.ToString() == selectedPaintName);
			if (selectedMusic != null)
			{
				if (!selectedMusic.ContainsKey("id") ||
				    !selectedMusic.ContainsKey("name") ||
				    !int.TryParse(selectedMusic["id"]?.ToString(), out var paint)) return;
				var image = selectedMusic["image"]?.ToString() ?? "";
				if (Config.Additional.ShowSkinImage)
				{
					_playerWeaponImage[player.Slot] = image;
					AddTimer(2.0f, () => _playerWeaponImage.Remove(player.Slot), TimerFlags.STOP_ON_MAPCHANGE);
				}

				PlayerInfo playerInfo = new PlayerInfo
				{
					UserId = player.UserId,
					Slot = player.Slot,
					Index = (int)player.Index,
					SteamId = player.SteamID.ToString(),
					Name = player.PlayerName,
					IpAddress = player.IpAddress?.Split(":")[0]
				};
				
				if (paint != 0)
				{
					foreach (var team in teamsToCheck)
					{
						playerMusic[team] = (ushort)paint;
					}
				}
				else
				{
					foreach (var team in teamsToCheck)
					{
						playerMusic[team] = 0;
					}
				}
				
				GivePlayerMusicKit(player);

				if (!string.IsNullOrEmpty(Localizer["wp_music_menu_select"]))
				{
					player.Print(Localizer["wp_music_menu_select", selectedPaintName]);
				}

				if (WeaponSync != null)
				{
					_ = Task.Run(async () =>
					{
						await WeaponSync.SyncMusicToDatabase(playerInfo, (ushort)paint, teamsToCheck);
					});
				}
			}
			else
			{
				PlayerInfo playerInfo = new PlayerInfo
				{
					UserId = player.UserId,
					Slot = player.Slot,
					Index = (int)player.Index,
					SteamId = player.SteamID.ToString(),
					Name = player.PlayerName,
					IpAddress = player.IpAddress?.Split(":")[0]
				};

				foreach (var team in teamsToCheck)
				{
					playerMusic[team] = 0;
				}
				
				GivePlayerMusicKit(player);

				if (!string.IsNullOrEmpty(Localizer["wp_music_menu_select"]))
				{
					player.Print(Localizer["wp_music_menu_select", Localizer["None"]]);
				}

				if (WeaponSync != null)
				{
					_ = Task.Run(async () =>
					{
						await WeaponSync.SyncMusicToDatabase(playerInfo, 0, teamsToCheck);
					});
				}
			}
		};

		musicSelectionMenu.AddMenuOption(Localizer["None"], handleMusicSelection);
		// Add weapon options to the weapon selection menu
		foreach (var music in MusicList)
		{
			var paintName = music["name"]?.ToString() ?? "";
			if (paintName.Length > 0)
				Utility.AddOption(musicSelectionMenu, paintName, handleMusicSelection, image: music["image"]?.ToString());
		}
		Utility.SetCurrent(musicSelectionMenu, player =>
			GPlayersMusic.TryGetValue(player.Slot, out var kits) && kits.TryGetValue(MenuTeam(player), out var id) && id != 0
				? MusicList.FirstOrDefault(m => m["id"]?.ToString() == id.ToString())?["name"]?.ToString()
				: Localizer["None"]);

		// Command to open the weapon selection menu for players
		_config.Additional.CommandMusic.ForEach(c =>
		{
			AddCommand($"css_{c}", "Music selection menu", (player, info) =>
			{
				if (!Utility.IsPlayerValid(player) || !_gBCommandsAllowed) return;

				if (player == null || player.UserId == null) return;

				if (!CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime) ||
				    DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow))
				{
					CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
					musicSelectionMenu.Open(player);
					return;
				}
				if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
				{
					player.Print(Localizer["wp_command_cooldown"]);
				}
			});
		});
	}
	
	private void SetupPinsMenu()
	{
		var pinsSelectionMenu = Utility.CreateMenu(Localizer["wp_pins_menu_title"]);
		if (pinsSelectionMenu == null) return;
		pinsSelectionMenu.PostSelectAction = PostSelectAction.Close;

		var handlePinsSelection = (CCSPlayerController? player, ChatMenuOption option) =>
		{
			if (!Utility.IsPlayerValid(player) || player is null) return;

			var selectedPaintName = option.Text;

			var playerPins = GPlayersPin.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, ushort>());
			var teamsToCheck = player.TeamNum < 2 
				? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } 
				: [player.Team];

			var selectedPin = PinsList.FirstOrDefault(g => g.ContainsKey("name") && g["name"]?.ToString() == selectedPaintName);
			if (selectedPin != null)
			{
				if (!selectedPin.ContainsKey("id") ||
				    !selectedPin.ContainsKey("name") ||
				    !int.TryParse(selectedPin["id"]?.ToString(), out var paint)) return;
				var image = selectedPin["image"]?.ToString() ?? "";
				if (Config.Additional.ShowSkinImage)
				{
					_playerWeaponImage[player.Slot] = image;
					AddTimer(2.0f, () => _playerWeaponImage.Remove(player.Slot), TimerFlags.STOP_ON_MAPCHANGE);
				}

				PlayerInfo playerInfo = new PlayerInfo
				{
					UserId = player.UserId,
					Slot = player.Slot,
					Index = (int)player.Index,
					SteamId = player.SteamID.ToString(),
					Name = player.PlayerName,
					IpAddress = player.IpAddress?.Split(":")[0]
				};
				
				if (paint != 0)
				{
					foreach (var team in teamsToCheck)
					{
						playerPins[team] = (ushort)paint; // Set pin for each team
					}
				}
				else
				{
					foreach (var team in teamsToCheck)
					{
						playerPins[team] = 0; // Set pin for each team
					}
				}

				if (!string.IsNullOrEmpty(Localizer["wp_pins_menu_select"]))
				{
					player.Print(Localizer["wp_pins_menu_select", selectedPaintName]);
				}
				
				GivePlayerPin(player);
				
				if (WeaponSync != null)
				{
					_ = Task.Run(async () =>
					{
						await WeaponSync.SyncPinToDatabase(playerInfo, (ushort)paint, teamsToCheck);
					});
				}
			}
			else
			{
				PlayerInfo playerInfo = new PlayerInfo
				{
					UserId = player.UserId,
					Slot = player.Slot,
					Index = (int)player.Index,
					SteamId = player.SteamID.ToString(),
					Name = player.PlayerName,
					IpAddress = player.IpAddress?.Split(":")[0]
				};

				foreach (var team in teamsToCheck)
				{
					playerPins[team] = 0; // Set music for each team
				}

				if (!string.IsNullOrEmpty(Localizer["wp_pins_menu_select"]))
				{
					player.Print(Localizer["wp_pins_menu_select", Localizer["None"]]);
				}
				
				GivePlayerPin(player);

				if (WeaponSync != null)
				{
					_ = Task.Run(async () =>
					{
						await WeaponSync.SyncPinToDatabase(playerInfo, 0, teamsToCheck);
					});
				}
			}
		};

		pinsSelectionMenu.AddMenuOption(Localizer["None"], handlePinsSelection);
		// Add weapon options to the weapon selection menu
		foreach (var pin in PinsList)
		{
			var paintName = pin["name"]?.ToString() ?? "";
			if (paintName.Length > 0)
				Utility.AddOption(pinsSelectionMenu, paintName, handlePinsSelection, image: pin["image"]?.ToString());
		}
		Utility.SetCurrent(pinsSelectionMenu, player =>
			GPlayersPin.TryGetValue(player.Slot, out var pins) && pins.TryGetValue(MenuTeam(player), out var id) && id != 0
				? PinsList.FirstOrDefault(m => m["id"]?.ToString() == id.ToString())?["name"]?.ToString()
				: Localizer["None"]);

		// Command to open the weapon selection menu for players
		_config.Additional.CommandPin.ForEach(c =>
		{
			AddCommand($"css_{c}", "Pin selection menu", (player, info) =>
			{
				if (!Utility.IsPlayerValid(player) || !_gBCommandsAllowed) return;

				if (player == null || player.UserId == null) return;

				if (!CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime) ||
				    DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow))
				{
					CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
					pinsSelectionMenu.Open(player);
					return;
				}
				
				if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
				{
					player.Print(Localizer["wp_command_cooldown"]);
				}
			});
		});
	}
}