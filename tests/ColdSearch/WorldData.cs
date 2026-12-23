using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using J = System.Text.Json.JsonElement;

static class WorldData
{
    static Point2 Point(J a, int i = 0) => new(a[i].GetSingle(), a[i + 1].GetSingle());
    static string Id(J a) => a.GetProperty("id").GetString()!;
    static CubicSegment[] Curves(J a) => a.GetProperty("curves").EnumerateArray()
        .Select(c => new CubicSegment(Point(c), Point(c,2), Point(c,4), Point(c,6), c[8].GetSingle())).ToArray();

    static ZoneShape ReadZone(J z)
    {
        var kind = z[0].GetString() switch {
            "StrongDangerZonePart" => ZoneKind.Strong, "WeakDangerZonePart" => ZoneKind.Weak,
            "HealZonePart" => ZoneKind.Heal, "SwampZonePart" => ZoneKind.Swamp, "ForcefieldZonePart" => ZoneKind.Excluded,
            _ => throw new InvalidDataException(z[0].GetString())
        };
        return z[1].GetString() switch {
            "circle" => ZoneShape.Circle(kind, Point(z,2), z[4].GetSingle()),
            "box" => ZoneShape.Box(kind, Point(z,2), Point(z,4), Point(z,6), Point(z,8), z[10].GetSingle()),
            "polygon" => ZoneShape.Polygon(kind, z[2].EnumerateArray().Select(v => Point(v))),
            _ => throw new InvalidDataException(z[1].GetString())
        };
    }

    // Only the raw scene and material fixtures are accepted. No game settings,
    // previous outputs, benchmarks or player recipes are loaded by the worker.
    public static SearchRequest Load(string directory, string mapId, string effect, int tier, string stock,
        OptimizationMode mode, bool allowVortex, bool safeOnly = SearchPolicy.SafeOnlyByDefault)
    {
        if (mapId is not ("Water" or "Oil" or "Wine") || tier is < 1 or > 3) throw new ArgumentException("map or tier");
        var common = JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(directory, "common.json")));
        var map = JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(directory, mapId + ".json")));
        if (Id(map) != mapId) throw new InvalidDataException("wrong map");
        float F(string name) => common.GetProperty(name).GetSingle();
        CurveModel Curve(string name) => new(common.GetProperty(name).EnumerateArray().Select(k =>
            new CurveKey(k[0].GetSingle(),k[1].GetSingle(),k[2].GetSingle(),k[3].GetSingle(),
                k[4].GetSingle(),k[5].GetSingle(),k[6].GetInt32())));
        var teleport = new TeleportationSettings(F("totalStrongIndicatorDamageOnFadeOut"), F("totalStrongIndicatorDamageOnFadeIn"),
            F("totalWeakIndicatorDamageOnFadeOut"), F("totalWeakIndicatorDamageOnFadeIn"),
            Curve("indicatorDisappearingScaleCurve"), Curve("indicatorAppearingScaleCurve"));
        var spin = new VortexSettings(Curve("vortexMovementFromHeatDependence"), F("vortexMovementSpeed"),
            F("vortexSpiralThetaPower"), F("vortexSpiralStep"));
        var physics = new PhysicsSettings(F("radius"), Point(common.GetProperty("offset")), F("indicatorStrongHealthDecreasingCoefficient"),
            F("indicatorWeakHealthDecreasingCoefficient"), F("indicatorHealingInZoneCoefficient"),
            map.GetProperty("instant").GetBoolean(), map.GetProperty("regen").GetSingle(),
            swampPathDeletion:F("indicatorInSwampPathDeletion"), swampSpeed:F("indicatorInSwampSpeed"),
            teleportation:teleport, vortex:spin, coldStirArc:F("indicatorSpeed") * Curve("indicatorSpeedCoalsHeatDependence").Evaluate(0) * F("fixed"),
            boxSkin:F("skin"), fixedDeltaTime:F("fixed"), useTriggerUpdates:true);
        var tiers = new TierRules(Curve("effectPowerDistanceDependence"), Curve("effectPowerAngleDistanceDependence"),
            F("middleEffectPowerPosition"));
        var size = Point(map.GetProperty("size")) * .5f;
        var bounds = new Bounds2(-size.X,-size.Y,size.X,size.Y);
        var vortices = map.GetProperty("vortexes").EnumerateArray().Select(v => {
            var entry = Point(v.GetProperty("pos"));
            var curves = Curves(v);
            var spacing = F("vortexSpacing");
            var prefix = v.GetProperty("start").GetSingle();
            var path = PathGeometry.Reconstruct(curves,spacing);
            var flight = path.Prefix(path.Length * prefix);
            return new VortexDefinition(Id(v),entry,Point(v.GetProperty("center")),v.GetProperty("radius").GetSingle(),
                entry + flight.End - flight.Points[0],null,curves,spacing,prefix);
        });
        var geometry = new MapGeometry(1,bounds,map.GetProperty("zones").EnumerateArray().Select(ReadZone),
            map.GetProperty("polygon").EnumerateArray().Select(p => Point(p)),vortices);
        var salts = common.GetProperty("salts");
        var auxiliary=Array.Empty<J>();
        AuxiliarySaltSettings? extra=null;
        if (stock=="extended")
        {
            var data=JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(directory,"auxiliary.json")));
            var life=data.GetProperty("SaltLife");
            var erase=data.GetProperty("SaltVoid");
            extra=new AuxiliarySaltSettings(Id(life),life.GetProperty("perGrain").GetSingle(),
                Id(erase),erase.GetProperty("perGrain").GetSingle());
            auxiliary=new[]{life,erase};
        }
        var rotation = new RotationSaltSettings(Id(salts[0]),Id(salts[0]),-F("sunSaltIndicatorRotationAngle"),
            Id(salts[1]),Id(salts[1]),-F("moonSaltIndicatorRotationAngle"));
        var definitions = common.GetProperty("ingredients").EnumerateArray().ToArray();
        var ingredients = definitions.Select(i => new IngredientDefinition(Id(i), Id(i), Curves(i), i.GetProperty("spacing").GetSingle(),
            i.GetProperty("start").GetSingle(),isTeleportation:i.GetProperty("crystal").GetBoolean()));
        var world = new WorldSnapshot(geometry, physics, tiers, ingredients, Point(map.GetProperty("origin")),
            map.GetProperty("rotation").GetSingle(), F("ladleIndicatorRotationMaxAngleAbs") / Curve("standardSpeedByPouring").Evaluate(1), rotation,extra);
        var points = map.GetProperty("effects").EnumerateArray().ToArray();
        var targets = points.Select(e => new EffectTarget(mapId + "/" + Id(e),Id(e),Id(e),Point(e.GetProperty("pos")),
            e.GetProperty("angle").GetSingle(),EffectDiscovery.Known)).ToArray();
        var target = targets.Single(t => t.EffectId == effect);
        var radius = physics.Radius + points.Single(e => Id(e) == effect).GetProperty("radius").GetSingle();
        // @file.json contains only inventory ids and positive counts. No
        // save, route, or solution is needed to replay a field benchmark.
        bool fromFile=stock.StartsWith("@",StringComparison.Ordinal);
        Dictionary<string,int>? limited = stock switch {
            _ when fromFile => JsonSerializer.Deserialize<Dictionary<string,int>>(File.ReadAllBytes(stock[1..]))
                ?? throw new InvalidDataException("empty stock file"),
            "full" or "extended" or "nosalt" or "organic" or "nominerals" or "rainbow" or "caps" => null,
            // Water/Fear field report. Only the 39 ingredients, no salts or recipes.
            "fear" => new() { ["CloudCrystal"]=4, ["FireCitrine"]=2, ["FrostSapphire"]=2, ["LifeCrystal"]=6,
                ["Coldleaf"]=7, ["DruidsRosemary"]=21, ["Firebell"]=1136, ["Fluffbloom"]=16,
                ["Goldthorn"]=70, ["Goodberry"]=32, ["GraspingRoot"]=55, ["HairyBanana"]=229,
                ["Icefruit"]=122, ["Lavaroot"]=39, ["Lifeleaf"]=115, ["Tangleweed"]=1244,
                ["Terraria"]=864, ["Thornstick"]=27, ["ThunderThistle"]=206, ["Waterbloom"]=832,
                ["Windbloom"]=576, ["DryadsSaddle"]=1269, ["FoggyParasol"]=77, ["GoblinMushroom"]=121,
                ["KrakenMushroom"]=28, ["LustMushroom"]=2, ["MadMushroom"]=597, ["Marshroom"]=78,
                ["MossShroom"]=144, ["Mudshroom"]=854, ["PhantomSkirt"]=75, ["Poopshroom"]=70,
                ["RainbowCap"]=17, ["ShadowChanterelle"]=94, ["StinkMushroom"]=871, ["SulphurShelf"]=572,
                ["Watercap"]=73, ["Weirdshroom"]=115, ["WitchMushroom"]=673 },
            // Water, five resistances. Inventory only, without routes or waypoints.
            "water5" => new() { ["Firebell"]=267, ["Goldthorn"]=34, ["Goodberry"]=19, ["HairyBanana"]=33,
                ["Icefruit"]=6, ["Lifeleaf"]=14, ["Tangleweed"]=105, ["Terraria"]=334, ["ThunderThistle"]=29,
                ["Waterbloom"]=222, ["Windbloom"]=82, ["DryadsSaddle"]=408, ["MadMushroom"]=166, ["Marshroom"]=33,
                ["Mudshroom"]=189, ["ShadowChanterelle"]=11, ["StinkMushroom"]=353, ["SulphurShelf"]=174,
                ["Weirdshroom"]=26, ["WitchMushroom"]=99 },
            // Stock immediately before the two-effect field report.
            "paired" => new() { ["DreamBeet"]=9, ["Featherbloom"]=18, ["Firebell"]=347, ["Goldthorn"]=8,
                ["Icefruit"]=32, ["Lifeleaf"]=116, ["Tangleweed"]=39, ["Terraria"]=286, ["Waterbloom"]=214,
                ["Windbloom"]=293, ["DryadsSaddle"]=248, ["MadMushroom"]=67, ["Mudshroom"]=2,
                ["StinkMushroom"]=218, ["SulphurShelf"]=160, ["WitchMushroom"]=3 },
            "start" => new() { ["Waterbloom"]=14, ["Terraria"]=14, ["Windbloom"]=11, ["Firebell"]=12 },
            "early" => new() { ["DreamBeet"]=9, ["Featherbloom"]=18, ["Firebell"]=279, ["Goldthorn"]=9,
                ["Icefruit"]=31, ["Lifeleaf"]=135, ["Tangleweed"]=14, ["Terraria"]=273, ["Waterbloom"]=190,
                ["Windbloom"]=238, ["DryadsSaddle"]=213, ["MadMushroom"]=40, ["Mudshroom"]=1,
                ["StinkMushroom"]=181, ["SulphurShelf"]=140 },
            _ => throw new ArgumentException("unknown stock profile")
        };
        var inventory = definitions.Concat(salts.EnumerateArray()).Concat(auxiliary).Select(i => {
            var ingredient = i.TryGetProperty("kind",out var kind);
            var category = !ingredient ? "Salt" : kind.GetInt32() switch { 2=>"Crystal",3=>"Herb",4=>"Mushroom",_=>throw new InvalidDataException() };
            var n = (stock is "rainbow" or "caps") && ingredient ? (Id(i) == "RainbowCap" ? (stock=="caps" ? 100 : 1) : 0) :
                limited?.GetValueOrDefault(Id(i)) ?? (stock == "organic" && category == "Crystal" ||
                !ingredient && stock is not ("full" or "extended" or "nominerals" or "rainbow" or "caps") ? 0 : 100000);
            return new InventoryEntry(Id(i),Id(i),category,n,ingredient,i.GetProperty("price").GetDouble(), priceKnown:true);
        }).Where(i => i.Count>0).ToArray();
        if (limited != null && inventory.Length != limited.Count) throw new InvalidDataException("missing stock ids");
        var brew = new BrewSnapshot(world.BasePosition,world.BaseAngle,1,0,0,"",0,"",0,[],[],new BrewMotion(0));
        var snapshot = new GameSnapshot(1,SnapshotAvailability.Ready,"",mapId,mapId,null,brew,inventory,targets);
        if (stock == "nominerals") snapshot = SearchPolicy.ForSearch(snapshot, false);
        return new SearchRequest(world,snapshot,target,radius,Polyline.Empty,true,false,$"{target.Id}/{tier}/{stock}/{mode}",
            allowRotationSalts:fromFile || stock is "full" or "extended" or "nominerals" or "rainbow" or "caps",allowVortex:allowVortex,optimization:mode,maxTargetTier:tier,safeOnly:safeOnly,
            // Offline fixtures use exactly the supplied inventory, including the full-stock and cap-only benchmarks.
            rainbowCap: RainbowCapMode.Salted);
    }
}
