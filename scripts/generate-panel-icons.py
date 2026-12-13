"""Builds the skin panel's pictures from the player's own CS2 files.

A custom HUD layout shows pictures only through CSS classes, so every item in data/*.json
gets a class whose background is its icon inside pak01 (nothing is redistributed):

    panorama/styles/custom_game/matchdesk/econ.vcss   .i<token> { background-image: url("s2r://...") }
    data/panel_icons.json                             item -> [token, rarity]

Usage: python scripts/generate-panel-icons.py [<CS2 game\\csgo folder>]
"""
import hashlib
import json
import os
import struct
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CSGO = sys.argv[1] if len(sys.argv) > 1 else r"C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game\csgo"
RARITIES = ["common", "uncommon", "rare", "mythical", "legendary", "ancient", "immortal"]


# skins with one name and several paint kits: Doppler phases and gems
VARIANTS = {"ruby": "Рубин", "sapphire": "Сапфир", "blackpearl": "Чёрная жемчужина", "emerald": "Изумруд"}


def skin_variant(kit):
    if not kit:
        return None
    for key, name in VARIANTS.items():
        if f"_{key}_" in kit + "_":
            return name
    if "_phase" in kit:
        return "Фаза " + kit.rsplit("_phase", 1)[1][:1]
    return None


def read_vpk(path):
    """VPK v2 directory: {'dir/name.ext': (archive, offset, length, preload)}"""
    with open(path, "rb") as f:
        data = f.read()
    sig, ver, tree = struct.unpack_from("<III", data, 0)
    assert sig == 0x55AA1234 and ver == 2, "not a VPK v2"
    pos, header = 28, 28
    entries = {}

    def string():
        nonlocal pos
        end = data.index(b"\0", pos)
        s = data[pos:end].decode("utf-8", "replace")
        pos = end + 1
        return s

    while True:
        ext = string()
        if not ext:
            break
        while True:
            folder = string()
            if not folder:
                break
            while True:
                name = string()
                if not name:
                    break
                _crc, preload, archive, offset, length, _term = struct.unpack_from("<IHHIIH", data, pos)
                pos += 18
                pre = data[pos:pos + preload]
                pos += preload
                full = (folder + "/" if folder != " " else "") + name + "." + ext
                if archive == 0x7FFF:
                    offset += header + tree
                entries[full] = (archive, offset, length, pre)
    return entries


def vpk_file(entries, name):
    archive, offset, length, pre = entries[name]
    if length == 0:
        return pre
    part = os.path.join(CSGO, "pak01_dir.vpk" if archive == 0x7FFF else f"pak01_{archive:03d}.vpk")
    with open(part, "rb") as f:
        f.seek(offset)
        return pre + f.read(length)


def parse_kv(text):
    """KeyValues 1 -> nested lists of (key, value); duplicate keys are kept"""
    tokens, i, n = [], 0, len(text)
    while i < n:
        c = text[i]
        if c.isspace():
            i += 1
        elif text.startswith("//", i):
            i = text.find("\n", i)
            i = n if i < 0 else i
        elif c in "{}":
            tokens.append(c)
            i += 1
        elif c == '"':
            j = i + 1
            buf = []
            while j < n and text[j] != '"':
                if text[j] == "\\" and j + 1 < n:
                    buf.append(text[j + 1])
                    j += 2
                    continue
                buf.append(text[j])
                j += 1
            tokens.append(("s", "".join(buf)))
            i = j + 1
        else:
            j = i
            while j < n and not text[j].isspace() and text[j] not in '{}"':
                j += 1
            tokens.append(("s", text[i:j]))
            i = j

    pos = 0

    def block():
        nonlocal pos
        out = []
        while pos < len(tokens):
            t = tokens[pos]
            if t == "}":
                pos += 1
                return out
            key = t[1]
            pos += 1
            if pos < len(tokens) and tokens[pos] == "{":
                pos += 1
                out.append((key, block()))
            elif pos < len(tokens):
                out.append((key, tokens[pos][1]))
                pos += 1
        return out

    return block()


def get(node, key):
    for k, v in node:
        if k == key:
            return v
    return None


def merged(node, key):
    out = []
    for k, v in node:
        if k == key and isinstance(v, list):
            out.extend(v)
    return out


def main():
    entries = read_vpk(os.path.join(CSGO, "pak01_dir.vpk"))
    textures = {k[:-len(".vtex_c")] for k in entries if k.startswith("panorama/images/") and k.endswith(".vtex_c")}
    items_game = get(parse_kv(vpk_file(entries, "scripts/items/items_game.txt").decode("utf-8", "replace")), "items_game")

    paint_kits = {kid: get(v, "name") for kid, v in merged(items_game, "paint_kits") if isinstance(v, list)}
    kit_rarity = dict((k, v) for k, v in merged(items_game, "paint_kits_rarity"))
    items = {d: v for d, v in merged(items_game, "items") if isinstance(v, list)}
    prefabs = {k: v for k, v in merged(items_game, "prefabs") if isinstance(v, list)}

    def item_field(item, field, depth=0):
        value = get(item, field)
        if value is not None or depth > 6:
            return value
        prefab = get(item, "prefab")
        for p in (prefab or "").split():
            if p in prefabs:
                value = item_field(prefabs[p], field, depth + 1)
                if value is not None:
                    return value
        return None

    # skin rarity from the collections' loot lists: "[cu_ak47_asiimov]weapon_ak47" in "set_x_ancient"
    loot_rarity = {}
    for name, entries_ in merged(items_game, "client_loot_lists"):
        suffix = name.rsplit("_", 1)[-1]
        if suffix in RARITIES and isinstance(entries_, list):
            for entry, _ in entries_:
                if entry.startswith("["):
                    loot_rarity[entry] = suffix

    css, out = {}, {"skin": {}, "weapon": {}, "glove": {}, "agent": {}, "music": {}, "pin": {}}
    missing = []

    def icon(path):
        """'panorama/images/econ/..._png' -> class token, or None when CS2 has no such picture"""
        if path not in textures:
            return None
        token = "i" + hashlib.sha1(path.encode()).hexdigest()[:9]
        old = css.setdefault(token, path)
        assert old == path, f"token collision {token}: {old} vs {path}"
        return token

    def base_icon(cls):
        return icon(f"panorama/images/econ/weapons/base_weapons/{cls}_png")

    def data(name):
        with open(os.path.join(ROOT, "data", name), encoding="utf-8") as f:
            return json.load(f)

    # default knives have no skins in the lists: CT and T pictures
    for cls in ("weapon_knife", "weapon_knife_t"):
        out["weapon"][cls] = base_icon(cls)

    # weapon and knife skins
    for s in data("skins_en.json"):
        cls, defindex, paint = s["weapon_name"], int(s["weapon_defindex"]), int(s["paint"])
        if cls not in out["weapon"]:
            out["weapon"][cls] = base_icon(cls)
        knife = cls.startswith("weapon_knife") or cls == "weapon_bayonet"
        if paint == 0:
            token, rarity = base_icon(cls), ("immortal" if knife else "common")
        else:
            kit = paint_kits.get(str(paint))
            token = icon(f"panorama/images/econ/default_generated/{cls}_{kit}_light_png") if kit else None
            if knife:
                rarity = "immortal"
            else:
                rarity = loot_rarity.get(f"[{kit}]{cls}")
                if rarity is None and kit in kit_rarity and kit_rarity[kit] in RARITIES:
                    rarity = RARITIES[min(RARITIES.index(kit_rarity[kit]) + 1, 5)]
        if token is None:
            missing.append(f"skin {cls} {paint}")
            token = base_icon(cls)
        entry = [token, rarity or "common"]
        variant = skin_variant(kit) if paint else None
        if variant:
            entry.append(variant)
        out["skin"][f"{defindex}:{paint}"] = entry

    # gloves: item name from its defindex
    for g in data("gloves_en.json"):
        defindex, paint = int(g["weapon_defindex"]), int(g["paint"])
        item = items.get(str(defindex))
        name = get(item, "name") if item else None
        kit = paint_kits.get(str(paint))
        token = icon(f"panorama/images/econ/default_generated/{name}_{kit}_light_png") if name and kit else None
        if token is None and paint != 0:
            missing.append(f"glove {defindex} {paint}")
        out["glove"][f"{defindex}:{paint}"] = [token, "immortal"]

    # agents: by model path, picture from the item's image_inventory
    agent_items = {}
    for _, item in items.items():
        model = item_field(item, "model_player")
        if model and model.startswith("characters/models/"):
            agent_items[model[len("characters/models/"):-len(".vmdl")]] = item
    for a in data("agents_en.json"):
        model = a["model"]
        item = agent_items.get(model)
        token = None
        rarity = "common"
        if item:
            inv = item_field(item, "image_inventory")
            token = icon(f"panorama/images/{inv}_png") if inv else None
            rarity = item_field(item, "item_rarity") or "common"
        if token is None and model != "null":
            token = icon(f"panorama/images/econ/characters/customplayer_{model.split('/')[-1]}_png")
        if token is None and model != "null":
            missing.append(f"agent {model}")
        out["agent"][model] = [token, rarity]
    # the default agent ("null" model): the map's own agents, CT and T pictures from the loadout
    for team in ("ct", "t"):
        out["agent"]["default_" + team] = [icon(f"panorama/images/econ/characters/customplayer_{team}_map_based_png"), "common"]
    # every player model by name (tm_leet_variantb): the plugin shows the map's default agent it sees in game
    out["character"] = {}
    prefix = "panorama/images/econ/characters/customplayer_"
    for path in sorted(textures):
        if path.startswith(prefix) and path.endswith("_png") and not path.endswith("_square_png"):
            out["character"][path[len(prefix):-len("_png")]] = icon(path)
    # default gloves and music kit: not in the item lists
    for team in ("ct", "t"):
        out["glove"]["default_" + team] = [icon(f"panorama/images/econ/weapons/base_weapons/{team}_gloves_png"), "common"]
    out["music"]["default"] = [icon("panorama/images/econ/music_kits/default_png"), "common"]

    # music kits
    music = {k: v for k, v in merged(items_game, "music_definitions") if isinstance(v, list)}
    for m in data("music_en.json"):
        node = music.get(str(m["id"]))
        inv = get(node, "image_inventory") if node else None
        token = icon(f"panorama/images/{inv}_png") if inv else None
        if token is None:
            missing.append(f"music {m['id']}")
        out["music"][str(m["id"])] = [token, "rare"]

    # pins and other collectibles
    for p in data("collectibles_en.json"):
        item = items.get(str(p["id"]))
        inv = item_field(item, "image_inventory") if item else None
        token = icon(f"panorama/images/{inv}_png") if inv else None
        if token is None:
            missing.append(f"pin {p['id']}")
        out["pin"][str(p["id"])] = [token, (item_field(item, "item_rarity") if item else None) or "common"]

    vcss = os.path.join(ROOT, "panorama", "styles", "custom_game", "matchdesk", "econ.vcss")
    with open(vcss, "w", encoding="utf-8", newline="\n") as f:
        f.write("/* Generated by scripts/generate-panel-icons.py, do not edit. Pictures from the player's own CS2. */\n")
        for token, path in sorted(css.items()):
            f.write(f'.{token} {{ background-image: url( "s2r://{path}.vtex" ); }}\n')
    with open(os.path.join(ROOT, "data", "panel_icons.json"), "w", encoding="utf-8", newline="\n") as f:
        json.dump(out, f, ensure_ascii=False, separators=(",", ":"), sort_keys=True)

    print(f"{len(css)} pictures, {len(missing)} items without one")
    for m in missing[:40]:
        print("  no picture:", m)


if __name__ == "__main__":
    main()
