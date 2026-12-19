namespace Agent24.Services;

public enum EtatBon { Ouvert, Pris, Expire, Annule }

public enum ResultatPrise { Pris, DejaPris, Expire, Annule, Ambigu, Introuvable }

public enum ResultatDesistement { Desiste, PasLePreneur, Ambigu, Introuvable }

/// <summary>Un bon de livraison diffusé dans le groupe des livreurs.</summary>
public class BonOuvert
{
    public string Code { get; init; } = "";
    public Guid CommerceId { get; init; }
    public Guid ConversationId { get; init; }
    public string Groupe { get; init; } = "";
    // Le bon complet (avec le contact du client), envoyé en privé au livreur qui prend la course.
    public string TexteComplet { get; init; } = "";
    // Le bon tel qu'il est diffusé dans le groupe (sans contact) : rediffusé tel quel après un désistement.
    public string TexteGroupe { get; init; } = "";
    public DateTime Expire { get; set; }
    // Identifiants des messages du bon dans le groupe (le bon peut être diffusé plusieurs fois après des désistements).
    public List<string> IdsMessagesGroupe { get; } = new();
    public EtatBon Etat { get; set; } = EtatBon.Ouvert;
    public string? PreneurNom { get; set; }
    // Identifiant normalisé du livreur qui a pris le bon (numéro ou @lid) : sert à le reconnaître en privé.
    public string? PreneurCible { get; set; }
}

/// <summary>
/// Les bons de livraison en attente d'un livreur, EN MÉMOIRE (singleton). Le premier livreur qui répond « Je prends » gagne :
/// la prise se fait sous verrou, donc jamais deux livreurs pour un même bon.
/// Limite de la V1 : un redémarrage de l'application fait oublier les bons.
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

    /// <summary>
    /// Forme comparable d'un identifiant WhatsApp : minuscules, sans suffixe d'appareil (« :12 »),
    /// et un numéro nu égale son « @s.whatsapp.net ». Un « @lid » reste un @lid.
    /// </summary>
    public static string NormaliserId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        id = id.Trim().ToLowerInvariant();

        var arobase = id.IndexOf('@');
        var utilisateur = arobase >= 0 ? id[..arobase] : id;
        var suffixe = arobase >= 0 ? id[arobase..] : "";

        var deuxPoints = utilisateur.IndexOf(':');
        if (deuxPoints >= 0) utilisateur = utilisateur[..deuxPoints];
        if (suffixe == "@s.whatsapp.net") suffixe = "";

        return utilisateur + suffixe;
    }

    public BonOuvert Ajouter(string code, Guid commerceId, Guid conversationId, string groupe, string texteComplet, string texteGroupe)
    {
        var bon = new BonOuvert
        {
            Code = code, CommerceId = commerceId, ConversationId = conversationId, Groupe = groupe,
            TexteComplet = texteComplet, TexteGroupe = texteGroupe, Expire = DateTime.UtcNow + Duree
        };
        lock (_verrou) _bons[code] = bon;
        return bon;
    }

    /// <summary>Retient l'identifiant d'un message du bon dans le groupe : un livreur qui y répond (citation) désigne ce bon.</summary>
    public void DefinirIdMessage(string code, string? idMessage)
    {
        if (string.IsNullOrEmpty(idMessage)) return;
        lock (_verrou)
            if (_bons.TryGetValue(code, out var bon) && !bon.IdsMessagesGroupe.Contains(idMessage))
                bon.IdsMessagesGroupe.Add(idMessage);
    }

    public void Retirer(string code)
    {
        lock (_verrou) _bons.Remove(code);
    }

    /// <summary>
    /// Un livreur dit « Je prends ». Le bon visé est : celui dont le code est écrit, sinon celui auquel il répond (citation),
    /// sinon l'unique bon ouvert. Le premier arrivé est pris ; les suivants reçoivent DejaPris, Expire ou Annule.
    /// </summary>
    public (ResultatPrise Resultat, BonOuvert? Bon) TenterPrendre(
        Guid commerceId, string? code, string? idMessageCite, string preneurNom, string preneurCible)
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
                bon = duCommerce.FirstOrDefault(b => b.IdsMessagesGroupe.Contains(idMessageCite));

                // wuzapi n'a pas toujours renvoyé l'identifiant du message : si un seul bon ouvert n'a pas d'identifiant, c'est lui.
                if (bon is null)
                {
                    var sansId = duCommerce.Where(b => b.IdsMessagesGroupe.Count == 0 && b.Etat == EtatBon.Ouvert && b.Expire > maintenant).ToList();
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
            if (bon.Etat == EtatBon.Annule) return (ResultatPrise.Annule, bon);
            if (bon.Etat == EtatBon.Expire || bon.Expire <= maintenant) return (ResultatPrise.Expire, bon);

            bon.Etat = EtatBon.Pris;
            bon.PreneurNom = preneurNom;
            bon.PreneurCible = NormaliserId(preneurCible);
            return (ResultatPrise.Pris, bon);
        }
    }

    /// <summary>
    /// Un livreur qui a pris un bon se désiste. Le bon visé est : celui dont le code est écrit, sinon celui auquel il répond,
    /// sinon l'unique bon qu'il a pris. Seul le livreur qui a pris le bon peut s'en désister : le bon est alors remis
    /// à disposition (nouveau délai complet). NomAncien = le nom du livreur qui se désiste.
    /// </summary>
    public (ResultatDesistement Resultat, BonOuvert? Bon, string? NomAncien) Desister(
        Guid commerceId, string? code, string? idMessageCite, IEnumerable<string> identifiantsLivreur)
    {
        var ids = identifiantsLivreur.Select(NormaliserId).Where(i => i.Length > 0).ToHashSet();

        lock (_verrou)
        {
            var duCommerce = _bons.Values.Where(b => b.CommerceId == commerceId).ToList();
            BonOuvert? bon = null;

            if (!string.IsNullOrEmpty(code))
            {
                bon = duCommerce.FirstOrDefault(b => b.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
            }
            else if (!string.IsNullOrEmpty(idMessageCite))
            {
                bon = duCommerce.FirstOrDefault(b => b.IdsMessagesGroupe.Contains(idMessageCite));
            }
            else
            {
                var miens = duCommerce.Where(b => b.Etat == EtatBon.Pris && b.PreneurCible is not null && ids.Contains(b.PreneurCible)).ToList();
                if (miens.Count > 1) return (ResultatDesistement.Ambigu, null, null);
                if (miens.Count == 1) bon = miens[0];
            }

            if (bon is null) return (ResultatDesistement.Introuvable, null, null);
            if (bon.Etat != EtatBon.Pris || bon.PreneurCible is null || !ids.Contains(bon.PreneurCible))
                return (ResultatDesistement.PasLePreneur, bon, null);

            var nomAncien = bon.PreneurNom;
            bon.Etat = EtatBon.Ouvert;
            bon.PreneurNom = null;
            bon.PreneurCible = null;
            bon.Expire = DateTime.UtcNow + Duree;
            return (ResultatDesistement.Desiste, bon, nomAncien);
        }
    }

    /// <summary>Les bons actuellement pris par ce livreur (reconnu par son numéro ou son identifiant).</summary>
    public List<BonOuvert> BonsPrisPar(Guid commerceId, IEnumerable<string> identifiantsLivreur)
    {
        var ids = identifiantsLivreur.Select(NormaliserId).Where(i => i.Length > 0).ToHashSet();
        if (ids.Count == 0) return new List<BonOuvert>();

        lock (_verrou)
            return _bons.Values
                .Where(b => b.CommerceId == commerceId && b.Etat == EtatBon.Pris && b.PreneurCible is not null && ids.Contains(b.PreneurCible))
                .ToList();
    }

    /// <summary>
    /// Le client annule : ferme tous les bons ouverts ou pris de sa conversation. Retourne chaque bon avec son état d'AVANT
    /// (pour prévenir le livreur seulement si le bon était pris).
    /// </summary>
    public List<(BonOuvert Bon, EtatBon Avant)> AnnulerParClient(Guid conversationId)
    {
        lock (_verrou)
        {
            var resultat = new List<(BonOuvert, EtatBon)>();
            foreach (var bon in _bons.Values.Where(b => b.ConversationId == conversationId && b.Etat is EtatBon.Ouvert or EtatBon.Pris))
            {
                resultat.Add((bon, bon.Etat));
                bon.Etat = EtatBon.Annule;
            }
            return resultat;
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
