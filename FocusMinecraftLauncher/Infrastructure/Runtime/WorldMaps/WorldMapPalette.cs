namespace FocusMinecraftLauncher.Infrastructure.Runtime.WorldMaps;

internal static class WorldMapPalette
{
    private const int Water = 0x476DAB;
    private const int Grass = 0x81A453;
    private const int Leaves = 0x4B773C;
    private const int Soil = 0x896746;
    private const int Sand = 0xDAC191;
    private const int Stone = 0x8B8E8D;
    private const int Wood = 0xAA8A56;
    private const int Snow = 0xEFF4F3;
    private const int Unknown = 0x938A82;

    public static int ForBlock(string? id)
    {
        if (string.IsNullOrEmpty(id)) return Unknown;
        if (id.StartsWith("minecraft:", StringComparison.Ordinal)) id = id[10..];
        else if (id.Contains(':')) return Unknown;
        return id switch
        {
            "air" or "cave_air" or "void_air" or "light" or "structure_void" or "barrier"
                or "short_grass" or "tall_grass" or "grass" or "fern" or "large_fern" or "vine"
                or "dandelion" or "poppy" or "dead_bush" or "torch" or "wall_torch" or "lantern" => 0,
            "water" or "bubble_column" or "kelp" or "kelp_plant" or "seagrass" or "tall_seagrass" => Water,
            "lava" => 0xC56434,
            "grass_block" or "moss_block" or "moss_carpet" or "lily_pad" => Grass,
            "dirt_path" or "farmland" => 0xA98754,
            "dirt" or "coarse_dirt" or "rooted_dirt" or "podzol" or "mud" or "mycelium" => Soil,
            "sand" or "sandstone" or "smooth_sandstone" => Sand,
            "red_sand" or "red_sandstone" or "terracotta" => 0xAC633D,
            "snow" or "snow_block" or "powder_snow" => Snow,
            "ice" or "packed_ice" or "blue_ice" or "frosted_ice" => 0x91BCE4,
            "deepslate" or "cobbled_deepslate" or "blackstone" or "basalt" or "obsidian" => 0x50565C,
            "bricks" or "brick_slab" or "brick_stairs" => 0xA36053,
            "granite" or "polished_granite" => 0xA17C6A,
            "diorite" or "calcite" or "quartz_block" => 0xCBCCC3,
            "gravel" or "stone" or "cobblestone" or "andesite" or "stone_bricks" or "bedrock" => Stone,
            _ => ForBlockFamily(id)
        };
    }

    private static int ForBlockFamily(string id)
    {
        if (id.EndsWith("_sapling", StringComparison.Ordinal) || id.EndsWith("_tulip", StringComparison.Ordinal))
            return 0;
        if (id is "cherry_leaves" or "pink_petals") return 0xCB8CA9;
        if (id.EndsWith("_leaves", StringComparison.Ordinal)) return Leaves;
        if (id.EndsWith("_log", StringComparison.Ordinal) || id.EndsWith("_wood", StringComparison.Ordinal)
            || id.EndsWith("_planks", StringComparison.Ordinal)) return Wood;
        if (id.EndsWith("_glass", StringComparison.Ordinal) || id is "glass") return 0xB6CBD2;
        if (id.Contains("stone", StringComparison.Ordinal) || id.EndsWith("_ore", StringComparison.Ordinal)) return Stone;
        if (!id.EndsWith("_wool", StringComparison.Ordinal)
            && !id.EndsWith("_concrete", StringComparison.Ordinal)
            && !id.EndsWith("_carpet", StringComparison.Ordinal)
            && !id.EndsWith("_terracotta", StringComparison.Ordinal)) return Unknown;
        return id[..id.LastIndexOf('_')] switch
        {
            "white" => Snow, "orange" => 0xD88C47, "magenta" => 0xAA62A9, "light_blue" => 0x75B6D4,
            "yellow" => 0xDABD4E, "lime" => 0x9DBD51, "pink" => 0xD788A1, "gray" => 0x555C61,
            "light_gray" => 0xA1A39E, "cyan" => 0x54989E, "purple" => 0x8462A8, "blue" => 0x4D62A5,
            "brown" => Soil, "green" => Leaves, "red" => 0xAB554C, "black" => 0x333338, _ => Unknown
        };
    }

    public static int ForLegacyId(int id) => id switch
    {
        0 or 6 or 31 or 32 or 37 or 38 or 39 or 40 or 50 or 51 or 59 or 106 => 0,
        2 or 111 or 175 => Grass,
        3 or 60 => Soil,
        8 or 9 => Water,
        10 or 11 => 0xC56434,
        12 or 24 => Sand,
        18 or 161 => Leaves,
        5 or 17 or 53 or 85 or 162 => Wood,
        78 or 80 => Snow,
        79 or 174 => 0x91BCE4,
        1 or 4 or 7 or 13 or 48 or 97 or 98 => Stone,
        45 => 0xA36053,
        20 or 95 => 0xB6CBD2,
        _ => Unknown
    };
}
