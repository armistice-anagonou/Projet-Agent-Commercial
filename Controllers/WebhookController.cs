using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agent24.Data;
using Agent24.Models;
using Agent24.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Agent24.Controllers;

public class WebhookController : Controller
{
    private readonly ILogger<WebhookController> _log;
    private readonly WuzapiOptions _opt;
    private readonly IServiceMessages _messages;
    private readonly FileMessages _file;
    private readonly AppDbContext _db;
    private readonly NotificateurConversations _notificateur;
    private readonly IStockageMedias _stockage;
    private readonly IMessagerie _messagerie;
    private readonly BonsOuverts _bons;
    private readonly MessagesLivraison _livraison;
    private readonly ActionsBons _actions;

    public WebhookController(
        ILogger<WebhookController> log, IOptions<WuzapiOptions> opt, IServiceMessages messages, FileMessages file, AppDbContext db,
        NotificateurConversations notificateur, IStockageMedias stockage, IMessagerie messagerie,
        BonsOuverts bons, MessagesLivraison livraison, ActionsBons actions)
    {
        _bons = bons;
        _livraison = livraison;
        _actions = actions;
        _messagerie = messagerie;
        _notificateur = notificateur;
        _stockage = stockage;
        _log = log;
        _opt = opt.Value;
        _messages = messages;
        _file = file;
        _db = db;
    }

    // Attention : cette action ne doit avoir AUCUN paramètre. Sinon MVC lance sa
    // liaison de modèle, qui consomme le corps des requêtes de type formulaire.
    //
    // Étape 2b : signature HMAC (sinon 401), puis session attendue.
    // Étape 4a : après l'enregistrement, on enfile l'id du message pour le traitement en arrière-plan.
    // Étape 3b : on analyse le message, on ignore ce qui ne nous concerne pas, on l'enregistre une seule fois.
    // Dans tous les cas où la requête est authentique, on répond 200.
    //
    // Appelé par wuzapi, jamais par un navigateur : ni session (AllowAnonymous), ni jeton anti-falsification
    // (IgnoreAntiforgeryToken : wuzapi envoie un formulaire sans jeton). La protection est la signature HMAC ci-dessous.
    [AllowAnonymous]
    [IgnoreAntiforgeryToken]
    [HttpPost("/webhook/wuzapi")]
    public async Task<IActionResult> Wuzapi()
    {
        // On garde les octets bruts : la signature se calcule sur eux, pas sur du texte reconstruit.
        using var memoire = new MemoryStream();
        await Request.Body.CopyToAsync(memoire, HttpContext.RequestAborted);
        var octets = memoire.ToArray();
        var corps = Encoding.UTF8.GetString(octets);

        // 1. Provenance : sans clé côté application, on refuse tout (jamais d'ouverture par défaut).
        if (string.IsNullOrEmpty(_opt.HmacKey))
        {
            _log.LogError("La variable WUZAPI_HMAC_KEY est absente : webhook refusé.");
            return StatusCode(500);
        }

        if (!SignatureValide(octets))
        {
            _log.LogWarning(
                "Webhook wuzapi refusé : signature absente ou invalide (en-tête x-hmac-signature : {Longueur} caractères reçus)",
                Request.Headers["x-hmac-signature"].ToString().Length);
            return Unauthorized();
        }

        // 2. Commerce : l'événement appartient au commerce dont NomSessionWuzapi est l'instanceName reçu.
        // Le corps est un formulaire : instanceName=commerce-<Id du commerce, format N>&jsonData=...&userID=...
        var champs = QueryHelpers.ParseQuery(corps);
        var instance = champs.TryGetValue("instanceName", out var valeurInstance) ? valeurInstance.ToString() : null;

        Guid? commerceId = null;
        if (!string.IsNullOrEmpty(instance))
        {
            commerceId = await _db.Commerces
                .Where(c => c.NomSessionWuzapi == instance)
                .Select(c => (Guid?)c.Id)
                .FirstOrDefaultAsync(HttpContext.RequestAborted);
        }

        if (commerceId is null)
        {
            _log.LogWarning("Webhook wuzapi ignoré : aucun commerce pour la session {Instance}", instance ?? "(absente)");
            return Ok();
        }

        // 3. Analyse du message (jamais d'exception : un champ manquant donne simplement null).
        var jsonData = champs.TryGetValue("jsonData", out var valeurJson) ? valeurJson.ToString() : null;
        var msg = LireMessage(jsonData);

        // Une seule ligne par événement, sans aucun contenu : ni texte de message, ni en-tête, ni corps brut.
        _log.LogInformation(
            "Webhook wuzapi : commerce {CommerceId}, événement {Type}, message {Id}, {Caracteres} caractère(s), clés du message [{ClesMessage}]",
            commerceId, msg.TypeEvenement ?? "(inconnu)", msg.IdMessage ?? "(sans id)", msg.Texte?.Length ?? 0, msg.ClesMessage);

        // Changement d'état de la connexion WhatsApp : on prévient la page Mon WhatsApp du commerce.
        if (msg.TypeEvenement is "Connected" or "Disconnected" or "PairSuccess" or "LoggedOut" or "QR")
        {
            await _notificateur.WhatsappMisAJourAsync(commerceId.Value);
            return Ok();
        }

        // 4. Ce qu'on ignore (réponse 200 + une ligne de journal).
        if (msg.TypeEvenement != "Message")
        {
            _log.LogInformation("Événement ignoré : type {Type} (ce n'est pas un message)", msg.TypeEvenement ?? "(inconnu)");
            return Ok();
        }

        // Aide à la configuration : affiche l'identifiant du groupe (à copier dans la ligne « GROUPE | ... » de la fiche).
        // Placé avant le test suivant pour fonctionner aussi quand le message est écrit depuis le téléphone du numéro lié.
        if (msg.Chat?.EndsWith("@g.us", StringComparison.Ordinal) == true)
            _log.LogInformation("Message dans le groupe WhatsApp {Groupe} (commerce {CommerceId})", msg.Chat, commerceId);

        if (msg.DeMoi)
        {
            _log.LogInformation("Message ignoré : envoyé par le numéro lié lui-même ({Id})", msg.IdMessage);
            return Ok();
        }

        // Groupe WhatsApp : seul le groupe des livreurs nous intéresse, et seulement pour « Je prends ».
        if (msg.Groupe || msg.Chat?.EndsWith("@g.us", StringComparison.Ordinal) == true)
        {
            await TraiterMessageGroupeAsync(commerceId.Value, msg);
            return Ok();
        }

        // On ne garde que les discussions privées : ni groupes, ni statuts, ni chaînes.
        var chatPrive = msg.Chat is not null
            && (msg.Chat.EndsWith("@s.whatsapp.net", StringComparison.Ordinal)
                || msg.Chat.EndsWith("@lid", StringComparison.Ordinal));
        if (msg.Groupe || !chatPrive)
        {
            _log.LogInformation("Message ignoré : discussion non privée ({Chat})", msg.Chat ?? "(inconnue)");
            return Ok();
        }

        // Seul un message dont on ne reconnaît aucun contenu est ignoré (réaction, message technique...).
        if (msg.Contenu is null)
        {
            _log.LogInformation("Message ignoré : aucun contenu reconnu ({Id})", msg.IdMessage);
            return Ok();
        }

        if (string.IsNullOrEmpty(msg.IdMessage))
        {
            _log.LogWarning("Message ignoré : identifiant du message absent du payload");
            return Ok();
        }

        // Vocal, image, sticker : le fichier est décodé et stocké ici. Texte et NonSupporte passent tels quels.
        var contenu = await PreparerContenuAsync(commerceId.Value, msg);

        // 5. Enregistrement unique. On ne passe pas RequestAborted : même si wuzapi raccroche,
        // on termine l'enregistrement plutôt que de perdre le message.
        Message? enregistre;
        try
        {
            enregistre = await _messages.EnregistrerEntrantAsync(
                commerceId.Value, msg.Chat!, msg.NomClient, msg.IdMessage, contenu.Texte, msg.DateMessage ?? DateTime.UtcNow,
                numeroTelephone: msg.NumeroTelephone,
                typeContenu: contenu.Type, mediaChemin: contenu.Chemin, mediaMime: contenu.Mime, dureeSecondes: contenu.Duree);
        }
        catch
        {
            await _stockage.SupprimerAsync(contenu.Chemin); // message non enregistré : le fichier resterait orphelin
            throw;
        }

        if (enregistre is null)
        {
            _log.LogInformation("Message {Id} déjà enregistré : doublon ignoré", msg.IdMessage);
            await _stockage.SupprimerAsync(contenu.Chemin); // le fichier du doublon ne sert à rien
        }
        else
        {
            _log.LogInformation("Message {Id} enregistré (conversation {ConversationId}, contenu {Type})",
                msg.IdMessage, enregistre.ConversationId, enregistre.TypeContenu);

            // Étape 4a : le traitement se fait en arrière-plan, on répond 200 tout de suite.
            // Jamais pour un doublon : seul un message nouvellement enregistré est enfilé.
            if (!enregistre.Traite) _file.Enfiler(enregistre.Id);
        }

        return Ok();
    }

    // Ce qu'on retient d'un événement wuzapi. Tout est facultatif : un champ absent reste null / false.
    private record MessageWuzapi(
        string? TypeEvenement = null,
        string? IdMessage = null,
        string? Chat = null,
        string? NomClient = null,
        string? Texte = null,
        DateTime? DateMessage = null,
        string? NumeroTelephone = null,
        bool DeMoi = false,
        bool Groupe = false,
        TypeContenu? Contenu = null, // null = rien de reconnu dans le message
        string? Mime = null,
        int? DureeSecondes = null,
        string? Base64 = null,
        string Cles = "", // noms des clés à la racine du JSON (diagnostic, jamais de valeurs)
        string ClesMessage = "", // noms des clés de event.Message, par exemple audioMessage (diagnostic, jamais de valeurs)
        DemandeMedia? Demande = null, // champs du message média, pour le télécharger auprès de wuzapi
        string? Expediteur = null, // identifiant WhatsApp de l'auteur du message (dans un groupe : le livreur)
        string? MessageCite = null); // identifiant du message auquel celui-ci répond (citation)

    // Message prêt à être enregistré : le texte lu par l'agent et, pour un média, son fichier stocké.
    private record ContenuPret(TypeContenu Type, string Texte, string? Chemin = null, string? Mime = null, int? Duree = null);

    private const string TexteFichierIllisible = "[Le client a envoyé un fichier que tu ne peux pas ouvrir.]";
    private const string TexteFichierVolumineux = "[Le client a envoyé un fichier trop volumineux que tu ne peux pas ouvrir.]";

    // Clés de message sans contenu pour le client (réaction, message technique...) : on les ignore.
    private static readonly HashSet<string> ClesTechniques = new()
    {
        "messageContextInfo", "senderKeyDistributionMessage", "protocolMessage", "reactionMessage",
        "encReactionMessage", "editedMessage", "conversation", "extendedTextMessage"
    };

    // jsonData ressemble à : { "event": { "Info": {...}, "Message": {...} }, "type": "Message" }
    private static MessageWuzapi LireMessage(string? jsonData)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonData ?? "");
            var racine = doc.RootElement;
            var info = Prop(Prop(racine, "event"), "Info");
            var message = Prop(Prop(racine, "event"), "Message");

            // Texte simple : "conversation". Texte avec réponse citée ou lien : "extendedTextMessage.text".
            var texte = Chaine(Prop(message, "conversation"));
            if (string.IsNullOrWhiteSpace(texte))
                texte = Chaine(Prop(Prop(message, "extendedTextMessage"), "text"));

            // Type de contenu. Texte d'abord ; sinon média ; sinon type non géré (texte de remplacement lu par l'agent).
            TypeContenu? contenu = null;
            string? mime = null;
            int? duree = null;
            JsonElement fichier = default; // l'objet audioMessage, imageMessage ou stickerMessage
            if (!string.IsNullOrWhiteSpace(texte))
            {
                contenu = TypeContenu.Texte;
            }
            else if (message.ValueKind == JsonValueKind.Object)
            {
                var audio = Prop(message, "audioMessage");
                var image = Prop(message, "imageMessage");
                var sticker = Prop(message, "stickerMessage");

                if (audio.ValueKind == JsonValueKind.Object)
                {
                    contenu = TypeContenu.Vocal;
                    fichier = audio;
                    mime = Chaine(Prop(audio, "mimetype"));
                    duree = Entier(Prop(audio, "seconds"));
                    texte = "";
                }
                else if (image.ValueKind == JsonValueKind.Object)
                {
                    contenu = TypeContenu.Image;
                    fichier = image;
                    mime = Chaine(Prop(image, "mimetype"));
                    texte = Chaine(Prop(image, "caption")) ?? ""; // la légende est le texte lu par l'agent
                }
                else if (sticker.ValueKind == JsonValueKind.Object)
                {
                    contenu = TypeContenu.Sticker;
                    fichier = sticker;
                    mime = Chaine(Prop(sticker, "mimetype"));
                    texte = "";
                }
                else
                {
                    var mot = MotNonSupporte(message);
                    if (mot is not null)
                    {
                        contenu = TypeContenu.NonSupporte;
                        texte = $"[Le client a envoyé {mot} que tu ne peux pas ouvrir.]";
                    }
                }
            }

            // wuzapi joint le fichier à la RACINE du JSON (base64, mimeType, fileName), à côté de event et type.
            // Lecture tolérante : on ne dépend ni de la casse des noms ni de leur présence.
            string? base64 = null, mimeRacine = null;
            var cles = new List<string>();
            if (racine.ValueKind == JsonValueKind.Object)
            {
                var media = contenu is TypeContenu.Vocal or TypeContenu.Image or TypeContenu.Sticker;
                foreach (var p in racine.EnumerateObject())
                {
                    cles.Add(p.Name);
                    if (!media) continue;
                    if (p.Name.Equals("base64", StringComparison.OrdinalIgnoreCase)) base64 = Chaine(p.Value);
                    else if (p.Name.Equals("mimeType", StringComparison.OrdinalIgnoreCase)) mimeRacine = Chaine(p.Value);
                }
            }

            // Champs qui permettent à wuzapi de télécharger le fichier quand il n'est pas joint au webhook.
            var demande = fichier.ValueKind == JsonValueKind.Object
                ? new DemandeMedia(
                    Chaine(PropSansCasse(fichier, "url")), Chaine(PropSansCasse(fichier, "directPath")),
                    Chaine(PropSansCasse(fichier, "mediaKey")), Chaine(PropSansCasse(fichier, "mimetype")),
                    Chaine(PropSansCasse(fichier, "fileEncSHA256")), Chaine(PropSansCasse(fichier, "fileSHA256")),
                    Entier(PropSansCasse(fichier, "fileLength")))
                : null;

            DateTime? date = null;
            if (DateTime.TryParse(Chaine(Prop(info, "Timestamp")), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d))
                date = DatesUtc.EnUtc(d); // Npgsql exige Kind = Utc pour une colonne timestamptz

            // Message cité (réponse à un message) : extendedTextMessage.contextInfo.stanzaID
            var citeId = Chaine(PropSansCasse(PropSansCasse(PropSansCasse(message, "extendedTextMessage"), "contextInfo"), "stanzaID"));

            return new MessageWuzapi(
                TypeEvenement: Chaine(Prop(racine, "type")),
                IdMessage: Chaine(Prop(info, "ID")),
                Chat: Chaine(Prop(info, "Chat")),
                NomClient: Chaine(Prop(info, "PushName")), // nom d'affichage WhatsApp de l'expéditeur
                Texte: texte,
                DateMessage: date,
                NumeroTelephone: NumeroDepuisJid(Chaine(Prop(info, "SenderAlt"))), // vrai numéro quand Chat est un @lid
                DeMoi: Booleen(Prop(info, "IsFromMe")),
                Groupe: Booleen(Prop(info, "IsGroup")),
                Contenu: contenu,
                Mime: mimeRacine ?? mime,
                DureeSecondes: duree,
                Base64: base64,
                Cles: string.Join(",", cles),
                ClesMessage: message.ValueKind == JsonValueKind.Object ? string.Join(",", message.EnumerateObject().Select(p => p.Name)) : "",
                Demande: demande,
                Expediteur: Chaine(Prop(info, "Sender")),
                MessageCite: citeId);
        }
        catch (JsonException)
        {
            return new MessageWuzapi();
        }
    }

    // Pour un type de message qu'on ne sait pas ouvrir : le mot utilisé dans le texte de remplacement.
    // Null si le message n'a aucun contenu pour le client (réaction, message technique...).
    private static string? MotNonSupporte(JsonElement message)
    {
        foreach (var p in message.EnumerateObject())
        {
            switch (p.Name)
            {
                case "videoMessage": return "une vidéo";
                case "documentMessage" or "documentWithCaptionMessage": return "un document";
                case "locationMessage" or "liveLocationMessage": return "une position";
                case "contactMessage" or "contactsArrayMessage": return "un contact";
            }
        }

        foreach (var p in message.EnumerateObject())
            if (!ClesTechniques.Contains(p.Name)) return "une pièce jointe";

        return null;
    }

    // Vocal, image, sticker : récupère le fichier (base64 joint au webhook, sinon téléchargement auprès de wuzapi) et le stocke.
    // Tout échec (fichier introuvable, trop gros, disque) donne un message NonSupporte avec un texte de remplacement.
    // Jamais de contenu, de base64, d'adresse ni de clé de média dans le journal.
    private async Task<ContenuPret> PreparerContenuAsync(Guid commerceId, MessageWuzapi msg)
    {
        var type = msg.Contenu!.Value;
        if (type is TypeContenu.Texte or TypeContenu.NonSupporte)
            return new ContenuPret(type, msg.Texte ?? "");

        var mime = (msg.Mime ?? "").Split(';')[0].Trim().ToLowerInvariant();
        if (mime.Length == 0) mime = null;

        // Certaines versions préfixent le base64 d'un « data:...;base64, ».
        var b64 = msg.Base64;
        if (b64 is not null && b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var virgule = b64.IndexOf(',');
            if (virgule >= 0) b64 = b64[(virgule + 1)..];
        }

        byte[]? octets = null;
        long taille = 0;
        var tropGros = false;
        string source;

        if (!string.IsNullOrEmpty(b64))
        {
            source = "webhook";

            // Estimation avant de décoder : on ne décode pas un fichier manifestement trop gros.
            taille = (long)b64.Length / 4 * 3;
            if (taille - 2 > _stockage.TailleMaxOctets)
            {
                tropGros = true;
            }
            else
            {
                try
                {
                    octets = Convert.FromBase64String(b64);
                    taille = octets.Length;
                    tropGros = taille > _stockage.TailleMaxOctets;
                }
                catch (FormatException)
                {
                    // octets reste null : traité plus bas comme un fichier illisible
                }
            }
        }
        else
        {
            // wuzapi n'a pas joint le fichier au webhook : on le télécharge par l'API de wuzapi.
            source = "téléchargement";

            if (msg.Demande?.FileLength > _stockage.TailleMaxOctets)
            {
                taille = msg.Demande.FileLength.Value;
                tropGros = true;
            }
            else
            {
                octets = await TelechargerAsync(commerceId, type, msg);
                if (octets is not null)
                {
                    taille = octets.Length;
                    tropGros = taille > _stockage.TailleMaxOctets;
                }
            }
        }

        // Diagnostic : aucune valeur de message, seulement des types et des tailles.
        _log.LogInformation(
            "Média reçu : type {Type}, clés à la racine [{Cles}], mimeType {Mime}, taille {Octets} octet(s), durée {Duree} s, fichier obtenu par {Source}",
            type, msg.Cles, mime ?? "(absent)", taille, msg.DureeSecondes?.ToString() ?? "(sans)", source);

        if (tropGros)
        {
            _log.LogWarning("Média {Type} ({Id}) non enregistré : fichier trop volumineux (maximum {Max} octets)",
                type, msg.IdMessage, _stockage.TailleMaxOctets);
            return new ContenuPret(TypeContenu.NonSupporte, TexteFichierVolumineux);
        }

        if (octets is null)
        {
            _log.LogWarning("Média {Type} ({Id}) non enregistré : fichier introuvable (obtenu par {Source})",
                type, msg.IdMessage, source);
            return new ContenuPret(TypeContenu.NonSupporte, TexteFichierIllisible);
        }

        try
        {
            var chemin = await _stockage.EnregistrerAsync(commerceId, octets, mime);
            return new ContenuPret(type, msg.Texte ?? "", chemin, mime, msg.DureeSecondes);
        }
        catch (IOException ex)
        {
            // Le message reste enregistré : on répond 200 plutôt que de le perdre.
            // Le message de l'IOException (levée par IStockageMedias) ne contient ni clé d'accès ni adresse : on peut le journaliser.
            _log.LogError("Média {Type} ({Id}) non enregistré : écriture impossible dans le stockage des médias ({Erreur})", type, msg.IdMessage, ex.Message);
            return new ContenuPret(TypeContenu.NonSupporte, TexteFichierIllisible);
        }
    }

    // Demande le fichier à wuzapi. Null si c'est impossible : l'erreur est journalisée et le message devient NonSupporte.
    private async Task<byte[]?> TelechargerAsync(Guid commerceId, TypeContenu type, MessageWuzapi msg)
    {
        if (msg.Demande is null) return null;

        try
        {
            var commerce = await _db.Commerces.AsNoTracking().FirstOrDefaultAsync(c => c.Id == commerceId);
            return commerce is null ? null : await _messagerie.TelechargerMediaAsync(commerce, type, msg.Demande);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
        {
            _log.LogWarning(ex, "Média {Type} ({Id}) : téléchargement impossible auprès de wuzapi", type, msg.IdMessage);
            return null;
        }
    }

    // Un message dans le groupe des livreurs. Seul « Je prends » (sur un bon ouvert) déclenche quelque chose ; le reste est ignoré.
    // Journal : jamais de contenu ni de numéro.
    private async Task TraiterMessageGroupeAsync(Guid commerceId, MessageWuzapi msg)
    {
        var prise = Livraison.EstPrise(msg.Texte);
        var desistement = !prise && Livraison.EstDesistement(msg.Texte);
        if (!prise && !desistement) return;

        var commerce = await _db.Commerces.AsNoTracking().FirstOrDefaultAsync(c => c.Id == commerceId);
        if (commerce is null) return;

        var groupe = Livraison.ExtraireGroupe(commerce.FicheCommerce);
        if (groupe is null || !string.Equals(groupe, msg.Chat, StringComparison.OrdinalIgnoreCase)) return;

        // Qui prend : son vrai numéro si wuzapi le donne, sinon son identifiant WhatsApp (@lid) qui sert aussi à lui écrire.
        var numero = msg.NumeroTelephone ?? NumeroDepuisJid(msg.Expediteur);
        var cible = numero ?? msg.Expediteur;
        if (string.IsNullOrWhiteSpace(cible))
        {
            _log.LogWarning("« Je prends » ignoré : expéditeur du message de groupe inconnu ({Id})", msg.IdMessage);
            return;
        }
        var nom = string.IsNullOrWhiteSpace(msg.NomClient) ? "un livreur" : msg.NomClient.Trim();

        if (desistement)
        {
            await TraiterDesistementGroupeAsync(commerce, groupe, msg, cible, nom);
            return;
        }

        var (resultat, bon) = _bons.TenterPrendre(commerceId, Livraison.CodeDansTexte(msg.Texte), msg.MessageCite, nom, cible);
        _log.LogInformation("« Je prends » dans le groupe des livreurs : {Resultat} (bon {Code})", resultat, bon?.Code ?? "(aucun)");

        switch (resultat)
        {
            case ResultatPrise.Pris when bon is not null:
                await EcrireAuGroupeAsync(commerce, groupe, $"✅ Bon *{bon.Code}* pris par *{nom}*. Il n'est plus disponible pour les autres livreurs.");

                // Le bon complet (avec le contact du client) part en privé chez le livreur.
                try
                {
                    await _messagerie.EnvoyerTexteAsync(commerce, cible,
                        $"✅ Vous avez pris le bon *{bon.Code}*. Voici les détails :\n\n{bon.TexteComplet}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning("Bon {Code} pris, mais envoi privé au livreur impossible ({Erreur})", bon.Code, ex.Message);
                    await EcrireAuGroupeAsync(commerce, groupe,
                        $"⚠️ {nom}, je n'ai pas pu vous écrire en privé pour le bon *{bon.Code}*. Écrivez-moi directement en message privé.");
                }

                // Le client sait que sa course est prise.
                await _livraison.PrevenirClientAsync(bon.ConversationId,
                    $"Bonne nouvelle : {nom} a pris votre livraison et va vous contacter très bientôt. Le prix final et l'heure se confirment directement avec lui.",
                    attenteResponsable: false);
                break;

            case ResultatPrise.DejaPris when bon is not null:
                await EcrireAuGroupeAsync(commerce, groupe, $"❌ {nom}, le bon *{bon.Code}* a déjà été pris par *{bon.PreneurNom}*.");
                break;

            case ResultatPrise.Annule when bon is not null:
                await EcrireAuGroupeAsync(commerce, groupe, $"⛔ {nom}, le bon *{bon.Code}* a été annulé par le client.");
                break;

            case ResultatPrise.Expire when bon is not null:
                await EcrireAuGroupeAsync(commerce, groupe, $"⌛ {nom}, le bon *{bon.Code}* a expiré.");
                break;

            case ResultatPrise.Ambigu:
                await EcrireAuGroupeAsync(commerce, groupe,
                    $"{nom}, plusieurs bons sont ouverts : répondez directement au bon voulu, ou écrivez *Je prends BL-xxxx-xxxx* avec son numéro.");
                break;
        }
    }

    // Un livreur écrit dans le groupe qu'il se désiste : le bon qu'il avait pris est remis à disposition des autres.
    private async Task TraiterDesistementGroupeAsync(Commerce commerce, string groupe, MessageWuzapi msg, string cible, string nom)
    {
        var (resultat, bon, nomAncien) = _bons.Desister(commerce.Id, Livraison.CodeDansTexte(msg.Texte), msg.MessageCite, new[] { cible });
        _log.LogInformation("Désistement dans le groupe des livreurs : {Resultat} (bon {Code})", resultat, bon?.Code ?? "(aucun)");

        if (resultat == ResultatDesistement.Desiste && bon is not null)
            await _actions.DesisterAsync(bon, nomAncien ?? nom, cible);
        else if (resultat == ResultatDesistement.Ambigu)
            await EcrireAuGroupeAsync(commerce, groupe,
                $"{nom}, vous avez plusieurs bons en cours : écrivez *Je me désiste BL-xxxx-xxxx* avec le numéro du bon.");
    }

    private async Task EcrireAuGroupeAsync(Commerce commerce, string groupe, string texte)
    {
        try
        {
            await _messagerie.EnvoyerTexteAsync(commerce, groupe, texte);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Message dans le groupe des livreurs impossible ({Erreur})", ex.Message);
        }
    }

    // "22901020304:12@s.whatsapp.net" -> "22901020304". Tout autre identifiant (@lid, vide) -> null.
    private static string? NumeroDepuisJid(string? jid)
    {
        const string suffixe = "@s.whatsapp.net";
        if (jid is null || !jid.EndsWith(suffixe, StringComparison.Ordinal)) return null;

        var utilisateur = jid[..^suffixe.Length];
        var deuxPoints = utilisateur.IndexOf(':'); // suffixe d'appareil éventuel
        if (deuxPoints >= 0) utilisateur = utilisateur[..deuxPoints];

        return utilisateur.Length > 0 && utilisateur.All(char.IsAsciiDigit) ? utilisateur : null;
    }

    // La propriété demandée, ou un JsonElement vide (ValueKind = Undefined) si elle est absente.
    private static JsonElement Prop(JsonElement parent, string nom) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(nom, out var valeur) ? valeur : default;

    // Comme Prop, sans tenir compte de la casse (URL, url...).
    private static JsonElement PropSansCasse(JsonElement parent, string nom)
    {
        if (parent.ValueKind != JsonValueKind.Object) return default;
        foreach (var p in parent.EnumerateObject())
            if (p.Name.Equals(nom, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return default;
    }

    private static string? Chaine(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static bool Booleen(JsonElement e) => e.ValueKind == JsonValueKind.True;

    // Entier JSON (nombre, ou texte numérique), sinon null.
    private static int? Entier(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n) ? n
        : e.ValueKind == JsonValueKind.String && int.TryParse(e.GetString(), out var t) ? t
        : null;

    // HMAC-SHA256 du corps brut, comparé à l'en-tête x-hmac-signature (hexadécimal).
    private bool SignatureValide(byte[] corps)
    {
        var recue = Request.Headers["x-hmac-signature"].ToString().Trim();
        if (recue.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase)) recue = recue[7..];
        if (recue.Length == 0) return false;

        byte[] signatureRecue;
        try
        {
            signatureRecue = Convert.FromHexString(recue);
        }
        catch (FormatException)
        {
            return false;
        }

        var attendue = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_opt.HmacKey), corps);
        return CryptographicOperations.FixedTimeEquals(attendue, signatureRecue);
    }
}
