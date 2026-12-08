using System;
using Brio.Core;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Frozen;
using System.Text.RegularExpressions;
namespace Brio.Resources.Extra;
public readonly record struct GamePathInfo(string Path, string DisplayName, string Expansion, string Subtype, string AssetType);

public sealed partial class PathIndex
{
    public static readonly Dictionary<string, string> ExpansionNames = new()
    {
        { "ffxiv", "Realm Reborn"   },
        { "ex1",   "Heavensward"    },
        { "ex2",   "Stormblood"     },
        { "ex3",   "Shadowbringers" },
        { "ex4",   "Endwalker"      },
        { "ex5",   "Dawntrail"      },
        //{ "ex6",   "Evercold"      },
    };

    public static readonly Dictionary<string, string> AssetTypeNames = new()
    {
        { "rck",  "Rock"      }, { "rock", "Rock"      }, { "roc",  "Rock"          },
        { "wal",  "Wall"      }, { "wall", "Wall"      },
        { "tre",  "Tree"      }, { "tree", "Tree"      },
        { "dor",  "Door"      },
        { "cel",  "Ceiling "  },
        { "plr",  "Pillar"    }, { "pil",  "Pillar"    }, { "pill", "Pillar"        },
        { "flo",  "Floor"     },
        { "lmp",  "Lamp"      }, { "lamp", "Lamp"      }, { "ligt", "Light"         }, { "lig",  "Light"     },
        { "gat",  "Gate"      }, { "gate", "Gate"      },
        { "fen",  "Fence"     },
        { "tow",  "Tower"     },
        { "obj",  "Object"    },
        { "nat",  "Nature"    },
        { "cry",  "Crystal"   },
        { "wat",  "Water"     }, { "sea",  "Sea"       },
        { "stc",  "Structure" },
        { "gls",  "Glass"     }, { "grs",  "Grass"     },
        { "box",  "Box"       },
        { "flw",  "Flower"    },
        { "bos",  "Boss"      },
        { "wep",  "Weapon"    },
        { "fnt",  "Furniture"       },
        { "rub",  "Rubble"          },
        { "cin",  "Coins"           },
        { "lsf",  "Landscape"       },
        { "arf",  "Miscellaneous"   },
        { "ter",  "Terrain"   }, { "plt",  "Foliage"  }, { "bsh",  "Foliage"        },
        { "gren", "Foliage"   },
        { "itm",  "Item"      },
        { "chr",  "Chair"     }, { "chair", "Chair"   }, { "cha",  "Chair"     },
        { "dsk",  "Desk"      }, { "desk", "Desk"     },
        { "rug",  "Rug"       },
        { "slf",  "Shelf"     }, { "shelf", "Shelf"   }, { "she",  "Shelf"          },
        { "win",  "Window"    },
        { "tbl",  "Table"     }, { "table", "Table"   },
        { "bed",  "Bed"       },
        { "sof",  "Sofa"      }, { "sofa", "Sofa"     },
        { "cab",  "Cabinet"   },
        { "sign", "Sign"      }, { "sgn",  "Sign"     },
        { "stl",  "Stall"     },
        { "ban",  "Banner"    },
        { "pot",  "Pot"       },
        { "str",  "Stairs"    },
        { "brg",  "Bridge"    },
        { "rof",  "Roof"      },
        { "fsh",  "Fish"      },
        { "door", "Door"      },
        { "fnc",  "Fence"     }, { "fenc", "Fence"   },
        { "flr",  "Floor"     }, { "flor", "Floor"   },
        { "rom",  "Room"      }, { "room", "Room"    },
        { "bas",  "Base"      }, { "base", "Base"    },
        { "air",  "Airship"   },
        { "boss", "Boss"      },
        { "step", "Steps"     }, { "stp",  "Steps"   },
        { "pip",  "Pipe"      },
        { "pol",  "Pole"      },
        { "ivy",  "Ivy"       }, { "tuta",  "Ivy"    },
        { "dec",  "Decoration"},
        { "bui",  "Building"  },
        { "sak",  "Railing"   }, { "saku", "Railing" },
        { "stn",  "Stone"     },
        { "rok",  "Rock"      }, { "rk",   "Rock"    },
    };

    public static readonly Dictionary<string, string> SubtypeNames = new()
    {
        { "fld",    "Field"         },
        { "dun",    "Dungeon"       },
        { "twn",    "Town"          },
        { "rad",    "Raid"          },
        { "evt",    "Event"         },
        { "cnt",    "Content"       },
        { "btl",    "Nier"          },
        { "alx",    "Alexander"     },
        // { "ome",    ""         },
        { "bah",    "Bahamut"       },
        { "chr",    "Cinematic"     },
        { "pvp",    "PVP"           },
        { "ind",    "Indoor"        },
        { "ang",    "Arena"         },
        { "nature",    "Earth"      },
        //{ "xbm",    ""        },
        { "jai",    "Jail"          },
        { "common", "Common"        },
    };

    //

    private readonly GamePathInfo[] _paths;
    private readonly FrozenDictionary<string, int> _byHash;
    private readonly MultiValueDictionary<string, string> _byFileName;

    public int Count => _paths.Length;
    public IReadOnlyList<GamePathInfo> Paths => _paths;
    public bool ContainsPath(string normalizedPath) => _byHash.ContainsKey(normalizedPath);

    //

    [GeneratedRegex(@"^[a-z]+", RegexOptions.Compiled)]
    private static partial Regex LeadingAlphaRegex();

    //

    private PathIndex(GamePathInfo[] paths, Dictionary<string, int> byHash, MultiValueDictionary<string, string> byFileName)
    {
        _paths = paths;
        _byHash = byHash.ToFrozenDictionary();
        _byFileName = byFileName;
    }

    public static PathIndex FromLines(IEnumerable<string> lines)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach(var line in lines)
        {
            var norm = PathData.Normalize(line);
            if(norm.Length > 0)
                set.Add(norm);
        }

        var infos = new GamePathInfo[set.Count];
        var byHash = new Dictionary<string, int>(infos.Length);
        var byFileName = new MultiValueDictionary<string, string>();
        var i = 0;
        foreach(var path in set)
        {
            var info = ParsePath(path);
            infos[i] = info;
            byHash[info.Path] = i;
            byFileName.Add(PathData.FileName(info.Path), info.Path);
            i++;
        }

        return new PathIndex(infos, byHash, byFileName);
    }

    public static GamePathInfo ParsePath(string path)
    {
        var splitPath = path.Split('/');
        string expansion = "Base Game";
        string subtype = "Unknown";

        if(splitPath.Length > 1 && splitPath[0] == "bg")
        {
            if(ExpansionNames.TryGetValue(splitPath[1], out var exp))
            {
                expansion = exp;
                if(splitPath.Length > 3 && SubtypeNames.TryGetValue(splitPath[3], out var subtypeName))
                    subtype = subtypeName;
                else if(splitPath.Length > 3)
                    subtype = splitPath[3];
            }
        }
        else if(splitPath[0] == "bgcommon" && splitPath.Length > 2)
        {
            subtype = SubtypeNames.TryGetValue(splitPath[1], out var subeTypeName) ? subeTypeName : splitPath[1];
        }

        var fileName = Path.GetFileNameWithoutExtension(path);
        var assetType = GetAssetType(fileName);

        return new GamePathInfo(path, $"{assetType} [{fileName}]", expansion, subtype, assetType);
    }

    private static string GetAssetType(string fileName)
    {
        var parts = fileName.Split('_', StringSplitOptions.RemoveEmptyEntries);

        string? group = null;
        foreach(var part in parts)
        {
            var match = LeadingAlphaRegex().Match(part);
            var alpha = match.Success ? match.Value : string.Empty;
            if(alpha.Length >= 2 && AssetTypeNames.TryGetValue(alpha, out var typename))
            {
                group = typename;
                break;
            }
        }

        return group ?? "Other";
    }

}
