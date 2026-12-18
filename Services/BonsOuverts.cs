namespace Agent24.Services;

public enum EtatBon { Ouvert, Pris, Expire }

public enum ResultatPrise { Pris, DejaPris, Expire, Ambigu, Introuvable }

/// <summary>Un bon de livraison diffusé dans le groupe des livreurs.</summary>
public class BonOuvert
{
    public string Code { get; init; } = "";
    public Guid CommerceId { get; init; }
    public Guid ConversationId { get; init; }
    public string Groupe { get; init; } = "";
    // Le bon complet (avec le contact du client), envoyé en privé au livreur qui prend la course.
    public string TexteComplet { get; init; } = "";
    public DateTime Expire { get; init; }
    public string? IdMessageGroupe { get; set; }
    public EtatBon Etat { get; set; } = EtatBon.Ouvert;
    public string? PreneurNom { get; set; }
}

/// <summary>
/// Les bons de livraison en attente d'un livreur, EN MÉMOIRE (singleton). Le premier livreur qui répond « Je prends » gagne :
/// la prise se fait sous verrou, donc jamais deux livreurs pour un même bon.
/// Limite de la V1 : un redémarrage de l'application fait oublier les bons ouverts.
/// </summary>
public class BonsOuverts
{
    private readonly object _verrou = new();
    private readonly Dictionary<string, BonOuvert> _bons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Durée de validité d'un bon (clé Livraison:ExpirationMinutes, 30 par défaut).</summary>
    public TimeSpan Duree { get; }

    public BonsOuverts(IConfiguration config)
    {
        var minutes = Math.Clamp(config.GetValue("Livraison:ExpirationMinutes", 30), 1, 1440);
        Duree = TimeSpan.FromMinutes(minutes);
    }

    public BonOuvert Ajouter(string code, Guid commerceId, Guid conversationId, string groupe, string texteComplet)
    {
        var bon = new BonOuvert
        {
            Code = code, CommerceId = commerceId, ConversationId = conversationId, Groupe = groupe,
            TexteComplet = texteComplet, Expire = DateTime.UtcNow + Duree
        };
        lock (_verrou) _bons[code] = bon;
        return bon;
    }

    /// <summary>Retient l'identifiant du message du bon dans le groupe : un livreur qui y répond (citation) désigne ce bon.</summary>
    public void DefinirIdMessage(string code, string? idMessage)
    {
        lock (_verrou)
            if (_bons.TryGetValue(code, out var bon)) bon.IdMessageGroupe = idMessage;
    }

    public void Retirer(string code)
    {
        lock (_verrou) _bons.Remove(code);
    }

    /// <summary>
    /// Un livreur dit « Je prends ». Le bon visé est : celui dont le code est écrit, sinon celui auquel il répond (citation),
    /// sinon l'unique bon ouvert. Le premier arrivé est pris ; les suivants reçoivent DejaPris ou Expire.
    /// </summary>
    public (ResultatPrise Resultat, BonOuvert? Bon) TenterPrendre(Guid commerceId, string? code, string? idMessageCite, string preneur)
    {
        lock (_verrou)
        {
            var maintenant = DateTime.UtcNow;
            var duCommerce = _bons.Values.Where(b => b.CommerceId == commerceId).ToList();
            BonOuvert? bon = null;

            if (!string.IsNullOrEmpty(code))
            {
                bon = duCommerce.FirstOrDefault(b => b.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
            }
            else if (!string.IsNullOrEmpty(idMessageCite))
            {
                bon = duCommerce.FirstOrDefault(b => b.IdMessageGroupe == idMessageCite);

                // wuzapi n'a pas toujours renvoyé l'identifiant du message : si un seul bon ouvert n'a pas d'identifiant, c'est lui.
                if (bon is null)
                {
                    var sansId = duCommerce.Where(b => b.IdMessageGroupe is null && b.Etat == EtatBon.Ouvert && b.Expire > maintenant).ToList();
                    if (sansId.Count == 1) bon = sansId[0];
                }
            }
            else
            {
                var ouverts = duCommerce.Where(b => b.Etat == EtatBon.Ouvert && b.Expire > maintenant).ToList();
                if (ouverts.Count > 1) return (ResultatPrise.Ambigu, null);
                if (ouverts.Count == 1) bon = ouverts[0];
            }

            if (bon is null) return (ResultatPrise.Introuvable, null);
            if (bon.Etat == EtatBon.Pris) return (ResultatPrise.DejaPris, bon);
            if (bon.Etat == EtatBon.Expire || bon.Expire <= maintenant) return (ResultatPrise.Expire, bon);

            bon.Etat = EtatBon.Pris;
            bon.PreneurNom = preneur;
            return (ResultatPrise.Pris, bon);
        }
    }

    /// <summary>Marque comme expirés les bons ouverts dont le délai est passé et les retourne (pour prévenir le client). Purge les vieux bons.</summary>
    public List<BonOuvert> ExtraireExpires()
    {
        lock (_verrou)
        {
            var maintenant = DateTime.UtcNow;
            var expires = _bons.Values.Where(b => b.Etat == EtatBon.Ouvert && b.Expire <= maintenant).ToList();
            foreach (var b in expires) b.Etat = EtatBon.Expire;

            foreach (var code in _bons.Where(p => p.Value.Expire < maintenant.AddHours(-12)).Select(p => p.Key).ToList())
                _bons.Remove(code);

            return expires;
        }
    }
}
