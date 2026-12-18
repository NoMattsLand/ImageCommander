using System.Text;

namespace ImageCommander.Logic.Recognition.Content;

/// <summary>CLIP was trained on English captions. Common German words of a picture search are translated word by
/// word ("Hund am Strand" → "dog at the beach"); unknown words stay as they are (names, English words, places).</summary>
public static class SearchTranslation
{
    public static string ToEnglish(string query)
    {
        var words = query.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>(words.Length);
        foreach (var word in words)
        {
            var english = Translate(word);
            if (english.Length > 0) result.Add(english);
        }
        return result.Count > 0 ? string.Join(' ', result) : query.Trim();
    }

    private static string Translate(string word)
    {
        var w = word.ToLowerInvariant();
        if (Words.TryGetValue(w, out var e)) return e;
        // plural and case endings: Hunde, Katzen, Bäume (Baum), Kindern, Autos
        foreach (var ending in new[] { "ern", "en", "er", "e", "n", "s" })
        {
            if (w.Length <= ending.Length + 2 || !w.EndsWith(ending, StringComparison.Ordinal)) continue;
            var stem = w[..^ending.Length];
            if (Words.TryGetValue(stem, out e) || Words.TryGetValue(WithoutUmlaut(stem), out e)) return e;
        }
        return word;
    }

    private static string WithoutUmlaut(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(ch switch { 'ä' => 'a', 'ö' => 'o', 'ü' => 'u', _ => ch });
        return sb.ToString();
    }

    private static readonly Dictionary<string, string> Words = new(StringComparer.Ordinal)
    {
        // small words
        ["der"] = "", ["die"] = "", ["das"] = "", ["den"] = "", ["dem"] = "", ["des"] = "",
        ["ein"] = "a", ["eine"] = "a", ["einer"] = "a", ["einem"] = "a", ["einen"] = "a",
        ["und"] = "and", ["oder"] = "or", ["mit"] = "with", ["ohne"] = "without", ["am"] = "at the", ["im"] = "in the",
        ["an"] = "at", ["auf"] = "on", ["in"] = "in", ["unter"] = "under", ["über"] = "over", ["vor"] = "in front of",
        ["hinter"] = "behind", ["neben"] = "next to", ["bei"] = "at", ["beim"] = "at the", ["zum"] = "to the", ["zur"] = "to the",
        ["von"] = "of", ["vom"] = "from the", ["viele"] = "many", ["zwei"] = "two", ["drei"] = "three", ["vier"] = "four",
        ["groß"] = "big", ["große"] = "big", ["großer"] = "big", ["klein"] = "small", ["kleine"] = "small", ["kleiner"] = "small",
        ["alt"] = "old", ["alte"] = "old", ["neu"] = "new", ["schön"] = "beautiful", ["lustig"] = "funny", ["nass"] = "wet",
        // colours
        ["rot"] = "red", ["rote"] = "red", ["roter"] = "red", ["rotes"] = "red", ["blau"] = "blue", ["blaue"] = "blue", ["blauer"] = "blue",
        ["grün"] = "green", ["grüne"] = "green", ["gelb"] = "yellow", ["gelbe"] = "yellow", ["schwarz"] = "black", ["schwarze"] = "black",
        ["weiß"] = "white", ["weiße"] = "white", ["weiss"] = "white", ["grau"] = "grey", ["braun"] = "brown", ["rosa"] = "pink",
        ["pink"] = "pink", ["lila"] = "purple", ["orange"] = "orange", ["bunt"] = "colorful", ["bunte"] = "colorful",
        // people
        ["mensch"] = "person", ["menschen"] = "people", ["person"] = "person", ["personen"] = "people", ["leute"] = "people",
        ["kind"] = "child", ["kinder"] = "children", ["baby"] = "baby", ["babys"] = "babies", ["junge"] = "boy", ["mädchen"] = "girl",
        ["mann"] = "man", ["männer"] = "men", ["frau"] = "woman", ["frauen"] = "women", ["familie"] = "family", ["oma"] = "grandmother",
        ["opa"] = "grandfather", ["gruppe"] = "group", ["gruppenfoto"] = "group photo", ["selfie"] = "selfie", ["paar"] = "couple",
        ["gesicht"] = "face", ["lächeln"] = "smiling", ["lachen"] = "laughing", ["lachend"] = "laughing", ["schlafen"] = "sleeping",
        ["schlafend"] = "sleeping", ["brautpaar"] = "bride and groom", ["braut"] = "bride",
        // animals
        ["hund"] = "dog", ["hunde"] = "dogs", ["welpe"] = "puppy", ["katze"] = "cat", ["katzen"] = "cats", ["pferd"] = "horse",
        ["pferde"] = "horses", ["kuh"] = "cow", ["kühe"] = "cows", ["vogel"] = "bird", ["vögel"] = "birds", ["fisch"] = "fish",
        ["ente"] = "duck", ["schaf"] = "sheep", ["schafe"] = "sheep", ["ziege"] = "goat", ["schwein"] = "pig", ["huhn"] = "chicken",
        ["hase"] = "rabbit", ["kaninchen"] = "rabbit", ["hamster"] = "hamster", ["meerschweinchen"] = "guinea pig", ["elefant"] = "elephant",
        ["löwe"] = "lion", ["giraffe"] = "giraffe", ["affe"] = "monkey", ["bär"] = "bear", ["tier"] = "animal", ["tiere"] = "animals",
        ["zoo"] = "zoo", ["schmetterling"] = "butterfly", ["delfin"] = "dolphin", ["schildkröte"] = "turtle", ["eichhörnchen"] = "squirrel",
        // nature and places
        ["strand"] = "beach", ["meer"] = "sea", ["see"] = "lake", ["ozean"] = "ocean", ["wasser"] = "water", ["welle"] = "wave",
        ["wellen"] = "waves", ["fluss"] = "river", ["bach"] = "stream", ["wasserfall"] = "waterfall", ["berg"] = "mountain",
        ["berge"] = "mountains", ["gebirge"] = "mountains", ["alpen"] = "alps", ["hügel"] = "hill", ["wald"] = "forest",
        ["baum"] = "tree", ["bäume"] = "trees", ["blume"] = "flower", ["blumen"] = "flowers", ["rose"] = "rose", ["wiese"] = "meadow",
        ["feld"] = "field", ["garten"] = "garden", ["park"] = "park", ["himmel"] = "sky", ["wolke"] = "cloud", ["wolken"] = "clouds",
        ["sonne"] = "sun", ["sonnenuntergang"] = "sunset", ["sonnenaufgang"] = "sunrise", ["mond"] = "moon", ["sterne"] = "stars",
        ["regenbogen"] = "rainbow", ["regen"] = "rain", ["schnee"] = "snow", ["eis"] = "ice", ["nebel"] = "fog", ["gewitter"] = "thunderstorm",
        ["winter"] = "winter", ["sommer"] = "summer", ["herbst"] = "autumn", ["frühling"] = "spring", ["nacht"] = "night",
        ["abend"] = "evening", ["morgen"] = "morning", ["insel"] = "island", ["wüste"] = "desert", ["sand"] = "sand", ["felsen"] = "rocks",
        ["höhle"] = "cave", ["landschaft"] = "landscape", ["natur"] = "nature", ["palme"] = "palm tree", ["palmen"] = "palm trees",
        ["stadt"] = "city", ["dorf"] = "village", ["straße"] = "street", ["strasse"] = "street", ["brücke"] = "bridge",
        ["haus"] = "house", ["häuser"] = "houses", ["kirche"] = "church", ["dom"] = "cathedral", ["burg"] = "castle", ["schloss"] = "castle",
        ["turm"] = "tower", ["hafen"] = "harbor", ["markt"] = "market", ["platz"] = "square", ["spielplatz"] = "playground",
        ["schwimmbad"] = "swimming pool", ["pool"] = "pool", ["hotel"] = "hotel", ["museum"] = "museum", ["kirmes"] = "funfair",
        ["jahrmarkt"] = "funfair", ["flughafen"] = "airport", ["bahnhof"] = "train station", ["schule"] = "school",
        ["kindergarten"] = "kindergarten", ["küche"] = "kitchen", ["wohnzimmer"] = "living room", ["schlafzimmer"] = "bedroom",
        ["bad"] = "bathroom", ["badezimmer"] = "bathroom", ["zimmer"] = "room", ["balkon"] = "balcony", ["terrasse"] = "terrace",
        ["innen"] = "indoors", ["draußen"] = "outdoors", ["zelt"] = "tent", ["camping"] = "camping", ["skyline"] = "skyline",
        // things and food
        ["auto"] = "car", ["autos"] = "cars", ["fahrrad"] = "bicycle", ["rad"] = "bicycle", ["motorrad"] = "motorcycle", ["bus"] = "bus",
        ["zug"] = "train", ["flugzeug"] = "airplane", ["boot"] = "boat", ["schiff"] = "ship", ["traktor"] = "tractor",
        ["essen"] = "food", ["kuchen"] = "cake", ["torte"] = "cake", ["geburtstagstorte"] = "birthday cake", ["pizza"] = "pizza",
        ["eiscreme"] = "ice cream", ["obst"] = "fruit", ["gemüse"] = "vegetables", ["brot"] = "bread", ["frühstück"] = "breakfast",
        ["grillen"] = "barbecue", ["grill"] = "barbecue", ["getränk"] = "drink", ["bier"] = "beer", ["wein"] = "wine", ["kaffee"] = "coffee",
        ["tisch"] = "table", ["stuhl"] = "chair", ["sofa"] = "sofa", ["couch"] = "couch", ["bett"] = "bed", ["fenster"] = "window",
        ["tür"] = "door", ["buch"] = "book", ["bücher"] = "books", ["spielzeug"] = "toy", ["ball"] = "ball", ["luftballon"] = "balloon",
        ["luftballons"] = "balloons", ["geschenk"] = "present", ["geschenke"] = "presents", ["kerze"] = "candle", ["kerzen"] = "candles",
        ["weihnachtsbaum"] = "christmas tree", ["tannenbaum"] = "christmas tree", ["schneemann"] = "snowman", ["ostereier"] = "easter eggs",
        ["kürbis"] = "pumpkin", ["feuerwerk"] = "fireworks", ["feuer"] = "fire", ["lagerfeuer"] = "campfire", ["hut"] = "hat",
        ["brille"] = "glasses", ["kleid"] = "dress", ["anzug"] = "suit", ["kostüm"] = "costume", ["schuhe"] = "shoes",
        ["handy"] = "phone", ["computer"] = "computer", ["fernseher"] = "television", ["bildschirm"] = "screen", ["gitarre"] = "guitar",
        ["klavier"] = "piano", ["schild"] = "sign", ["dokument"] = "document", ["brief"] = "letter", ["rechnung"] = "invoice",
        ["quittung"] = "receipt", ["kassenbon"] = "receipt", ["zettel"] = "note", ["text"] = "text", ["bildschirmfoto"] = "screenshot",
        ["screenshot"] = "screenshot", ["karte"] = "map", ["zeichnung"] = "drawing", ["gemälde"] = "painting", ["foto"] = "photo",
        // events and activities
        ["geburtstag"] = "birthday party", ["party"] = "party", ["feier"] = "celebration", ["hochzeit"] = "wedding",
        ["weihnachten"] = "christmas", ["ostern"] = "easter", ["silvester"] = "new year's eve", ["karneval"] = "carnival",
        ["fasching"] = "carnival", ["halloween"] = "halloween", ["konzert"] = "concert", ["urlaub"] = "vacation", ["reise"] = "travel",
        ["wandern"] = "hiking", ["wanderung"] = "hiking", ["schwimmen"] = "swimming", ["baden"] = "bathing", ["tauchen"] = "diving",
        ["skifahren"] = "skiing", ["ski"] = "skiing", ["schlitten"] = "sled", ["rodeln"] = "sledding", ["fußball"] = "soccer",
        ["sport"] = "sports", ["spielen"] = "playing", ["spielend"] = "playing", ["tanzen"] = "dancing", ["kochen"] = "cooking",
        ["backen"] = "baking", ["laufen"] = "running", ["reiten"] = "horse riding", ["radfahren"] = "cycling", ["segeln"] = "sailing",
        ["einschulung"] = "first day of school", ["taufe"] = "baptism", ["kommunion"] = "communion", ["abschluss"] = "graduation",
    };
}
