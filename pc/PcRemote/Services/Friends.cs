using System.Text.Json;

namespace PcRemote.Services;

/// <summary>
/// Friend PCs: two PCs that swapped their "cards" (name, id, identity fingerprint, internet key, addresses) over an
/// encrypted connection, after the person at the other PC accepted. Friends are in each other's My PCs, reach each
/// other on the network or over the internet without links, and are allowed in without the "allow?" prompt.
/// Messages (from a signed-in PC, "pc-" id): {t:"friend", card…} → {t:"friend", ok, card…}; {t:"ask"} → {t:"ask", ok}.
/// </summary>
public static class Friends
{
    /// <summary>This PC's card.</summary>
    public static Dictionary<string, object?> MyCard(AppSettings s, bool remoteOn) => new()
    {
        ["id"] = s.DeviceId,
        ["n"] = s.PcName,
        ["fp"] = IdentityKey.Fingerprint,
        ["rk"] = remoteOn && s.RemoteKey.Length > 0 ? s.RemoteKey : null,
        ["h"] = WebServer.GetLocalIPv4().Take(4).ToArray(),
        ["p"] = s.Port,
    };

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>The PC id in a card (or "" if the card is unusable).</summary>
    public static string IdOf(JsonElement card)
    {
        string id = Str(card, "id");
        return id.Length is > 0 and <= 64 ? id : "";
    }

    /// <summary>
    /// Saves (or updates) a friend from its card: in My PCs with its keys, and allowed in over the internet.
    /// [address] = where it connected from, used when the card has no addresses.
    /// </summary>
    public static void Save(AppSettings s, JsonElement card, string? address = null)
    {
        string id = IdOf(card);
        if (id.Length == 0 || id == s.DeviceId) return;
        string name = Str(card, "n") is { Length: > 0 } n ? n[..Math.Min(n.Length, 60)] : "PC";
        string fp = Str(card, "fp");
        string rk = Str(card, "rk");
        string host = card.TryGetProperty("h", out var h) && h.ValueKind == JsonValueKind.Array && h.GetArrayLength() > 0
            ? h[0].GetString() ?? "" : address ?? "";
        int port = card.TryGetProperty("p", out var p) && p.TryGetInt32(out var pv) && pv is > 0 and < 65536 ? pv : AppSettings.DefaultPort;
        lock (s)
        {
            var k = s.RememberPc(id, fp);
            k.Name = name;
            k.Friend = true;
            if (k.Fingerprint.Length == 0) k.Fingerprint = fp; // pinned: a later different key is refused when connecting
            if (rk.Length >= 40) k.RemoteKey = rk;
            if (host.Length > 0) { k.Host = host; k.Port = port; }

            var phone = s.KnownPhones.FirstOrDefault(x => x.PhoneId == "pc-" + id);
            if (phone == null) s.KnownPhones.Insert(0, phone = new KnownPhone { PhoneId = "pc-" + id, Name = name + " (PC)", LastSeen = DateTime.Now });
            phone.RemoteAllowed = true;
            s.MergeDuplicatePcs(); // the same PC under an older id
            s.Save();
        }
    }

    /// <summary>Stops being friends on this side: not a friend any more, and asked again before it connects over the internet.</summary>
    public static void Remove(AppSettings s, string id)
    {
        lock (s)
        {
            var k = s.KnownPcs.FirstOrDefault(x => x.Id == id);
            if (k != null) k.Friend = false;
            var phone = s.KnownPhones.FirstOrDefault(x => x.PhoneId == "pc-" + id);
            if (phone != null) phone.RemoteAllowed = false;
            s.Save();
        }
    }

    public static bool IsFriend(AppSettings s, string id)
    {
        lock (s) return s.KnownPcs.Any(x => x.Id == id && x.Friend);
    }
}
