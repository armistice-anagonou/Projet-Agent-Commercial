using System.Text;
using System.Text.RegularExpressions;
using Agent24.Models;

namespace Agent24.Services;

/// <summary>Un livreur de l'annuaire. Numero = chiffres seuls, format international (ex. 22997000000).</summary>
public record Livreur(string Ref, string Nom, string Numero);

/// <summary>
/// Ce que le LLM transmet quand la demande de livraison est complète (voir le bloc [LIVRAISON] du prompt).
/// MessageClient : le texte à renvoyer au client (peut être vide : un message par défaut est alors utilisé).
/// </summary>
public record DemandeLivraison(
    string RefLivreur, string Depart, string Arrivee, string Colis,
    string? Destinataire, string? Telephone, string? MessageClient,
    string? Frais = null, string? Heure = null, string? TelephoneDestinataire = null)
{
    // Les trois informations indispensables au livreur (RefLivreur n'est plus utilisé : le bon part dans le groupe des livreurs).
    public bool Complete =>
        !Livraison.EstVide(Depart) && !Livraison.EstVide(Arrivee) && !Livraison.EstVide(Colis);
}

/// <summary>
/// Livraison par un livreur de l'annuaire : lecture de l'annuaire, lecture du bloc [LIVRAISON] écrit par le LLM,
/// mise en forme du bon de livraison diffusé dans le groupe WhatsApp des livreurs (et du bon complet envoyé à celui qui le prend).
///
/// L'annuaire se trouve dans la fiche du commerce (page Paramètres), une ligne par livreur :
///   LIVREUR | livreur-06 | VIGO SERVICES (VGS) | 22997000000
/// Ces lignes sont retirées de la fiche avant l'envoi au LLM : il ne voit jamais les numéros des livreurs.
/// </summary>
public static class Livraison
{
    public const string Marqueur = "[LIVRAISON]";

    // ---------------------------------------------------------------- Annuaire

    /// <summary>
    /// Sépare la fiche du commerce en : la fiche sans les lignes LIVREUR, et la liste des livreurs valides.
    /// Une ligne LIVREUR mal formée (numéro trop court, champ manquant) est retirée de la fiche et ignorée.
    /// </summary>
    public static (string Fiche, IReadOnlyList<Livreur> Livreurs) ExtraireAnnuaire(string? fiche)
    {
        var livreurs = new List<Livreur>();
        if (string.IsNullOrWhiteSpace(fiche)) return ("", livreurs);

        var restantes = new List<string>();
        foreach (var ligne in fiche.Replace("\r", "").Split('\n'))
        {
            var propre = ligne.Trim();

            // La ligne « GROUPE | id » est retirée de la fiche : le LLM n'a pas à la voir.
            if (propre.StartsWith("GROUPE", StringComparison.OrdinalIgnoreCase) && propre.Contains('|')) continue;

            if (!propre.StartsWith("LIVREUR", StringComparison.OrdinalIgnoreCase) || !propre.Contains('|'))
            {
                restantes.Add(ligne);
                continue;
            }

            // LIVREUR | réf | nom | numéro
            var parties = propre.Split('|').Select(p => p.Trim()).ToArray();
            if (parties.Length < 4) continue;

            var reference = parties[1];
            var nom = parties[2];
            var numero = NormaliserNumero(parties[3]);
            if (reference.Length == 0 || nom.Length == 0 || numero is null) continue;

            livreurs.Add(new Livreur(reference, nom, numero));
        }

        return (string.Join("\n", restantes).Trim(), livreurs);
    }

    /// <summary>
    /// L'identifiant du groupe WhatsApp des livreurs, lu dans la fiche du commerce, ligne :
    ///   GROUPE | 120363012345678901@g.us
    /// Null si la ligne est absente ou invalide.
    /// </summary>
    public static string? ExtraireGroupe(string? fiche)
    {
        if (string.IsNullOrWhiteSpace(fiche)) return null;

        foreach (var ligne in fiche.Replace("\r", "").Split('\n'))
        {
            var propre = ligne.Trim();
            if (!propre.StartsWith("GROUPE", StringComparison.OrdinalIgnoreCase) || !propre.Contains('|')) continue;

            var parties = propre.Split('|').Select(p => p.Trim()).ToArray();
            if (parties.Length < 2) continue;

            var jid = parties[1].ToLowerInvariant();
            if (jid.Length > 0 && !jid.Contains('@')) jid += "@g.us";
            if (Regex.IsMatch(jid, @"^[0-9\-]+@g\.us$")) return jid;
        }
        return null;
    }

    // « Je prends », « je le prends », « jprends »... (court : une phrase plus longue est une discussion, pas une prise).
    private static readonly Regex RegexPrise = new(@"\bje\s+(le\s+)?prends?\b|\bj'?prends?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RegexCodeBon = new(@"\bBL-\d{4}-\d{4}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // « Je me désiste », « je me désister », « j'annule », « je ne peux plus »... (court, comme pour la prise).
    private static readonly Regex RegexDesistement = new(
        @"\bd[ée]sist|\bj'?annule\b|\bje\s+n'?y\s+vais\s+plus\b|\bje\s+ne\s+(peux|pourrai)\s+plus\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Vrai si le message d'un livreur dit qu'il renonce au bon qu'il a pris.</summary>
    public static bool EstDesistement(string? texte) =>
        !string.IsNullOrWhiteSpace(texte) && texte.Length <= 80 && RegexDesistement.IsMatch(texte);

    /// <summary>Les identifiants sous lesquels le correspondant d'une conversation peut être reconnu (numéro, identifiant WhatsApp).</summary>
    public static List<string> IdentifiantsConversation(Conversation conversation)
    {
        var ids = new List<string>();
        var numero = NumeroConnu(conversation);
        if (numero is not null) ids.Add(numero);
        if (!string.IsNullOrWhiteSpace(conversation.NumeroClient)) ids.Add(conversation.NumeroClient);
        return ids;
    }

    /// <summary>Vrai si le message d'un livreur dit qu'il prend la course.</summary>
    public static bool EstPrise(string? texte) =>
        !string.IsNullOrWhiteSpace(texte) && texte.Length <= 80 && RegexPrise.IsMatch(texte);

    /// <summary>Le code de bon (BL-jjMM-XXXX) écrit dans le message, en majuscules, ou null.</summary>
    public static string? CodeDansTexte(string? texte)
    {
        if (string.IsNullOrWhiteSpace(texte)) return null;
        var m = RegexCodeBon.Match(texte);
        return m.Success ? m.Value.ToUpperInvariant() : null;
    }

    /// <summary>Chiffres seuls, 8 à 15. « +229 01 97 00 00 00 » et « 00229... » → « 2290197000000 ». Null si invalide.</summary>
    public static string? NormaliserNumero(string? brut)
    {
        if (string.IsNullOrWhiteSpace(brut)) return null;

        var chiffres = new string(brut.Where(char.IsAsciiDigit).ToArray());
        if (chiffres.StartsWith("00")) chiffres = chiffres[2..];

        // Numéro béninois écrit sans l'indicatif (10 chiffres commençant par 01) : on ajoute 229.
        if (chiffres.Length == 10 && chiffres.StartsWith("01")) chiffres = "229" + chiffres;

        return chiffres.Length is >= 8 and <= 15 ? chiffres : null;
    }

    /// <summary>Retrouve un livreur par sa référence (sans tenir compte de la casse, des espaces ni des tirets).</summary>
    public static Livreur? TrouverLivreur(IReadOnlyList<Livreur> livreurs, string? reference)
    {
        var cle = CleReference(reference);
        return cle.Length == 0 ? null : livreurs.FirstOrDefault(l => CleReference(l.Ref) == cle);
    }

    private static string CleReference(string? valeur) =>
        new string((valeur ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    /// <summary>
    /// Vrai si la conversation est celle d'un livreur de l'annuaire (il répond au numéro du commerce) :
    /// l'agent ne doit pas lui répondre comme à un client. Fonctionne si le vrai numéro est connu
    /// (NumeroTelephone, ou NumeroClient en @s.whatsapp.net).
    /// </summary>
    public static bool EstConversationDeLivreur(IReadOnlyList<Livreur> livreurs, Conversation conversation)
    {
        if (livreurs.Count == 0) return false;

        var numero = NumeroConnu(conversation);
        return numero is not null && livreurs.Any(l => l.Numero == numero);
    }

    /// <summary>Le vrai numéro du client (chiffres seuls) s'il est connu, sinon null (cas d'un identifiant @lid sans numéro).</summary>
    public static string? NumeroConnu(Conversation conversation)
    {
        var direct = NormaliserNumero(conversation.NumeroTelephone);
        if (direct is not null) return direct;

        const string suffixe = "@s.whatsapp.net";
        var chat = conversation.NumeroClient ?? "";
        return chat.EndsWith(suffixe, StringComparison.Ordinal) ? NormaliserNumero(chat[..^suffixe.Length]) : null;
    }

    // ---------------------------------------------------------------- Lecture de la réponse du LLM

    /// <summary>
    /// Lit un bloc de ce format (le texte avant le marqueur est ignoré) :
    ///   [LIVRAISON]
    ///   livreur: livreur-06
    ///   depart: ...
    ///   arrivee: ...
    ///   colis: ...
    ///   destinataire: ...              (facultatif : nom de la personne qui reçoit)
    ///   telephone_destinataire: ...    (facultatif)
    ///   telephone: ...                 (facultatif : téléphone du client)
    ///   frais: ...                     (facultatif : frais de livraison)
    ///   heure: ...                     (facultatif : heure de livraison souhaitée)
    ///   ---
    ///   Message pour le client.
    /// Retourne null si le marqueur est absent.
    /// </summary>
    public static DemandeLivraison? LireDemande(string reponse)
    {
        var debut = reponse.IndexOf(Marqueur, StringComparison.OrdinalIgnoreCase);
        if (debut < 0) return null;

        var corps = reponse[(debut + Marqueur.Length)..].Replace("\r", "");
        var champs = new Dictionary<string, string>();
        var lignesMessage = new List<string>();
        var apresSeparateur = false;

        foreach (var brute in corps.Split('\n'))
        {
            var ligne = brute.Trim();

            if (!apresSeparateur)
            {
                if (Regex.IsMatch(ligne, @"^-{3,}$")) { apresSeparateur = true; continue; }

                var m = Regex.Match(ligne,
                    @"^[\*\-\s]*(?<cle>telephone_destinataire|téléphone_destinataire|livreur|depart|départ|arrivee|arrivée|colis|destinataire|telephone|téléphone|frais|heure)[\*\s]*:\s*(?<val>.*)$",
                    RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    champs[SansAccents(m.Groups["cle"].Value)] = m.Groups["val"].Value.Trim().Trim('*').Trim();
                    continue;
                }

                if (ligne.Length == 0) continue; // ligne vide entre les champs
            }

            lignesMessage.Add(ligne);
        }

        var message = Regex.Replace(string.Join("\n", lignesMessage).Trim(), @"\n{3,}", "\n\n");

        return new DemandeLivraison(
            champs.GetValueOrDefault("livreur", ""),
            champs.GetValueOrDefault("depart", ""),
            champs.GetValueOrDefault("arrivee", ""),
            champs.GetValueOrDefault("colis", ""),
            Nettoyer(champs.GetValueOrDefault("destinataire")),
            Nettoyer(champs.GetValueOrDefault("telephone")),
            message.Length == 0 ? null : message,
            Nettoyer(champs.GetValueOrDefault("frais")),
            Nettoyer(champs.GetValueOrDefault("heure")),
            Nettoyer(champs.GetValueOrDefault("telephone_destinataire")));
    }

    /// <summary>Vrai pour une valeur vide ou sans lettre ni chiffre (« … », « - », « ? »).</summary>
    public static bool EstVide(string? valeur) => string.IsNullOrWhiteSpace(valeur) || !valeur.Any(char.IsLetterOrDigit);

    private static string? Nettoyer(string? valeur) => EstVide(valeur) ? null : valeur!.Trim();

    private static string SansAccents(string texte) =>
        texte.ToLowerInvariant().Replace('é', 'e').Replace('è', 'e');

    // ---------------------------------------------------------------- Bon de livraison

    // Ligne de rappel ajoutée à chaque bon (le livreur ne doit prendre que les courses de sa zone).
    private const string RappelZone = "🙏 Merci de prendre cette course uniquement si vous êtes dans la zone et savez traiter un bon.";

    /// <summary>
    /// Le bon envoyé au livreur. Le numéro du client vient en priorité de la conversation (fiable), sinon de ce que
    /// le client a écrit. L'heure est affichée dans le fuseau du commerce.
    /// </summary>
    public static string FormaterBon(
        DemandeLivraison demande, Commerce commerce, Conversation conversation, DateTime dateLocale, string codeBon)
    {
        var telephone = NumeroConnu(conversation) ?? NormaliserNumero(demande.Telephone);
        var nomClient = string.IsNullOrWhiteSpace(conversation.NomClient) ? null : conversation.NomClient.Trim();

        var frais = UneLigne(demande.Frais, 120);
        var heure = UneLigne(demande.Heure, 80) ?? "à préciser par le client";
        var nomDestinataire = UneLigne(demande.Destinataire, 80);
        var contactDestinataire = ContactWhatsApp(demande.TelephoneDestinataire);

        var sb = new StringBuilder();
        sb.AppendLine($"📦 *BON DE LIVRAISON {commerce.Nom.Trim().ToUpperInvariant()}*");
        sb.AppendLine($"N° {codeBon} · {dateLocale:dd/MM/yyyy HH:mm}");
        sb.AppendLine();
        sb.AppendLine($"📦 *Nature du colis* : {demande.Colis.Trim()}");
        sb.AppendLine($"📍 *Départ* : {demande.Depart.Trim()}");
        sb.AppendLine($"🏁 *Arrivée* : {demande.Arrivee.Trim()}");
        if (frais is not null)
            sb.AppendLine($"💰 *Frais de livraison* : {frais}");
        sb.AppendLine($"🕐 *Heure de livraison* : {heure}");
        sb.AppendLine();

        sb.Append("☎️ *Client (départ)* : ");
        if (nomClient is not null) sb.Append(nomClient).Append(" · ");
        sb.AppendLine(telephone is not null ? $"+{telephone} (https://wa.me/{telephone})" : "joignable via le WhatsApp de " + commerce.Nom);

        if (nomDestinataire is not null || contactDestinataire is not null)
        {
            sb.Append("📞 *Destinataire (arrivée)* : ");
            sb.AppendLine(string.Join(" · ", new[] { nomDestinataire, contactDestinataire }.Where(x => x is not null)));
        }
        sb.AppendLine();

        sb.AppendLine(frais is not null
            ? "💬 Contactez le client dès maintenant pour confirmer le prix et l'heure avant le départ."
            : "💬 Contactez le client dès maintenant et convenez du prix avec lui avant le départ.");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Le bon diffusé dans le groupe des livreurs : AUCUN contact (ni client, ni destinataire), tout le monde le voit.
    /// Le bon complet part en privé au livreur qui répond « Je prends ».
    /// </summary>
    public static string FormaterBonGroupe(DemandeLivraison demande, Commerce commerce, DateTime dateLocale, string codeBon, int minutesValidite)
    {
        var frais = UneLigne(demande.Frais, 120);
        var heure = UneLigne(demande.Heure, 80) ?? "à préciser par le client";

        var sb = new StringBuilder();
        sb.AppendLine($"📦 *BON DE LIVRAISON {commerce.Nom.Trim().ToUpperInvariant()}*");
        sb.AppendLine($"N° *{codeBon}* · {dateLocale:dd/MM/yyyy HH:mm}");
        sb.AppendLine();
        sb.AppendLine($"📦 *Nature du colis* : {demande.Colis.Trim()}");
        sb.AppendLine($"📍 *Départ* : {demande.Depart.Trim()}");
        sb.AppendLine($"🏁 *Arrivée* : {demande.Arrivee.Trim()}");
        if (frais is not null)
            sb.AppendLine($"💰 *Frais de livraison* : {frais}");
        sb.AppendLine($"🕐 *Heure de livraison* : {heure}");
        sb.AppendLine();
        sb.AppendLine("👉 Pour prendre cette course : *répondez à ce message* par *Je prends*.");
        sb.AppendLine($"⚡ Le premier qui répond la prend. Valable {minutesValidite} min.");
        sb.Append(RappelZone);
        return sb.ToString();
    }

    /// <summary>Texte sur une seule ligne (espaces réduits), tronqué à max caractères. Null si vide.</summary>
    private static string? UneLigne(string? valeur, int max)
    {
        if (EstVide(valeur)) return null;

        var texte = Regex.Replace(valeur!, @"\s+", " ").Trim();
        return texte.Length > max ? texte[..max].TrimEnd() : texte;
    }

    /// <summary>« +22997000000 (https://wa.me/22997000000) » si le numéro est valide, sinon le texte tel qu'écrit. Null si vide.</summary>
    private static string? ContactWhatsApp(string? valeur)
    {
        var numero = NormaliserNumero(valeur);
        return numero is not null ? $"+{numero} (https://wa.me/{numero})" : UneLigne(valeur, 60);
    }

    /// <summary>Un code court pour retrouver un bon : BL-jjMM-XXXX.</summary>
    public static string NouveauCode(DateTime dateLocale) =>
        $"BL-{dateLocale:ddMM}-{Random.Shared.Next(1000, 10000)}";

    /// <summary>Message au client quand le LLM n'en a pas écrit.</summary>
    public const string MessageClientParDefaut =
        "Votre demande de livraison a été diffusée à nos livreurs. Dès qu'un livreur la prend, il vous contacte. Le prix se convient directement avec lui.";

    /// <summary>Balise que le LLM place en tête de sa réponse quand le client annule clairement une livraison déjà transmise.</summary>
    public const string MarqueurAnnulation = "[ANNULER_LIVRAISON]";

    public const string MessageAnnulationParDefaut =
        "C'est noté, votre demande de livraison est annulée. N'hésitez pas à nous réécrire pour une nouvelle demande.";

    /// <summary>Empreinte d'une demande (trajet + colis) : sert à ne pas diffuser deux fois le même bon.</summary>
    public static string Empreinte(DemandeLivraison demande) =>
        string.Join("|", CleReference(demande.Depart), CleReference(demande.Arrivee), CleReference(demande.Colis));
}
