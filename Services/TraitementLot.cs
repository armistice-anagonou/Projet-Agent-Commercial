using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Agent24.Data;
using Agent24.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Agent24.Services;

// Traite un lot : tous les messages entrants non traités d'une conversation, avec UN appel au LLM et UNE réponse.
// Enregistré en singleton ; chaque lot utilise son propre scope (le DbContext est "scoped").
public class TraitementLot
{
    private const int MaxEssais = 3;
    private const int MaxCaracteresAttente = 300;
    private const string MessageAttenteParDefaut =
        "Merci pour votre message. Le responsable de la boutique vous écrira très bientôt. / Thank you for your message. The shop manager will write to you very soon.";
    private static readonly TimeSpan DelaiNouvelEssai = TimeSpan.FromSeconds(5);

    // Images (et stickers) transmises au LLM : au plus 4 par appel, dans ces formats seulement.
    private const int MaxImagesParAppel = 4;
    private const int MaxBase64Image = 5_000_000; // l'API Anthropic refuse une image de plus de 5 Mo
    private static readonly HashSet<string> FormatsImage = new() { "image/jpeg", "image/png", "image/webp", "image/gif" };

    // Ce qui est réellement parti lors d'un envoi en bulles.
    private class EnvoiBulles
    {
        public List<string> Envoyees { get; } = new();
        public string? IdPremier { get; set; }
        public DateTime DateEnvoi { get; set; }
        public bool InterrompuParCommercant { get; set; }
        public string Texte => string.Join("\n\n", Envoyees);
    }

    // Sort des images d'un lot : celles envoyées au LLM (par id de message), les illisibles, et celles au-delà de la limite.
    private record ImagesLot(Dictionary<Guid, ImageLlm> Envoyees, HashSet<Guid> Illisibles, HashSet<Guid> NonTransmises);

    private readonly IServiceScopeFactory _scopes;
    private readonly FileMessages _file;
    private readonly IStockageMedias _medias;
    private readonly TranscriptionOptions _transcription;
    private readonly LlmOptions _llmOptions;
    private readonly IConfiguration _config;
    private readonly NotificateurConversations _notificateur;
    private readonly ConvertisseurHeure _heure;
    private readonly BonsOuverts _bons;
    private readonly ActionsBons _actions;
    private readonly ILogger<TraitementLot> _log;
    private readonly SemaphoreSlim _appelsLlm; // limite les appels simultanés au LLM

    // Bons de livraison déjà envoyés (empreinte -> date) : évite un doublon si le lot est réessayé après l'envoi du bon,
    // ou si le LLM répète le bloc [LIVRAISON]. En mémoire seulement : suffisant pour un nouvel essai à quelques secondes.
    private static readonly TimeSpan DureeAntiDoublonBon = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, DateTime> _bonsEnvoyes = new();

    public TraitementLot(
        IServiceScopeFactory scopes, FileMessages file, IStockageMedias medias, IOptions<LlmOptions> llmOptions,
        IOptions<TranscriptionOptions> transcription, IConfiguration config,
        NotificateurConversations notificateur, ConvertisseurHeure heure, BonsOuverts bons, ActionsBons actions, ILogger<TraitementLot> log)
    {
        _scopes = scopes;
        _file = file;
        _medias = medias;
        _transcription = transcription.Value;
        _llmOptions = llmOptions.Value;
        _config = config;
        _notificateur = notificateur;
        _heure = heure;
        _bons = bons;
        _actions = actions;
        _log = log;
        _appelsLlm = new SemaphoreSlim(Math.Max(1, config.GetValue("Rafales:AppelsLlmSimultanes", 4)));
    }

    // Charge et traite le lot de la conversation. Retourne true si un nouvel essai est planifié après un échec.
    // Ne lance pas d'exception (sauf l'annulation à l'arrêt).
    public async Task<bool> TraiterAsync(Guid conversationId, CancellationToken ct)
    {
        var idsLot = new List<Guid>();
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var conversation = await db.Conversations
                .Include(c => c.Commerce)
                .FirstOrDefaultAsync(c => c.Id == conversationId, ct);
            if (conversation is null)
            {
                _log.LogWarning("Conversation {Id} introuvable en base : ignorée", conversationId);
                return false;
            }

            // Le lot : messages entrants non traités, du plus ancien au plus récent (ordre d'insertion : Position).
            // Les vocaux y entrent (transcrits en préparant le lot), les images et stickers aussi (transmis au LLM).
            var lot = await db.Messages
                .Where(m => m.ConversationId == conversationId
                    && m.Sens == SensMessage.Entrant
                    && !m.Traite
                    && (m.TypeContenu == TypeContenu.Texte || m.TypeContenu == TypeContenu.NonSupporte || m.TypeContenu == TypeContenu.Vocal
                        || m.TypeContenu == TypeContenu.Image || m.TypeContenu == TypeContenu.Sticker))
                .OrderBy(m => m.Position)
                .ToListAsync(ct);
            if (lot.Count == 0) return false;

            idsLot = lot.Select(m => m.Id).ToList();
            await TraiterLotAsync(scope, db, conversation, lot, ct);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await GererEchecAsync(conversationId, idsLot, ex, ct);
        }
    }

    private async Task TraiterLotAsync(IServiceScope scope, AppDbContext db, Conversation conversation, List<Message> lot, CancellationToken ct)
    {
        var commerce = conversation.Commerce;

        // Conversation en mode Humain : le commerçant répond lui-même. Les messages restent enregistrés,
        // mais l'agent n'appelle pas le LLM et ne répond pas.
        if (conversation.Mode == ModeConversation.Humain)
        {
            MarquerTraites(lot);
            await db.SaveChangesAsync(ct);
            _log.LogInformation("Lot de {Nombre} message(s) : conversation {ConversationId} en mode Humain, l'agent ne répond pas",
                lot.Count, conversation.Id);
            return;
        }

        // Un livreur de l'annuaire qui répond au numéro du commerce n'est pas un client : l'agent ne lui répond pas
        // (le commerçant voit son message dans la conversation et lui répond lui-même).
        var (_, livreurs) = Livraison.ExtraireAnnuaire(commerce.FicheCommerce);
        if (Livraison.EstConversationDeLivreur(livreurs, conversation))
        {
            MarquerTraites(lot);
            await db.SaveChangesAsync(ct);
            _log.LogInformation("Lot de {Nombre} message(s) : conversation {ConversationId} d'un livreur, l'agent ne répond pas",
                lot.Count, conversation.Id);
            return;
        }

        // Un livreur du groupe qui a pris un bon n'est pas un client : l'agent ne lui répond pas.
        // S'il écrit en privé qu'il se désiste, le bon est remis à disposition des autres livreurs.
        var identifiants = Livraison.IdentifiantsConversation(conversation);
        if (_bons.BonsPrisPar(commerce.Id, identifiants).Count > 0)
        {
            var textes = lot.Select(m => m.Texte).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (textes.Any(x => Livraison.EstDesistement(x)))
            {
                var code = textes.Select(x => Livraison.CodeDansTexte(x)).FirstOrDefault(c => c is not null);
                var (resultat, bon, nomAncien) = _bons.Desister(commerce.Id, code, null, identifiants);
                _log.LogInformation("Désistement en privé (conversation {ConversationId}) : {Resultat} (bon {Code})",
                    conversation.Id, resultat, bon?.Code ?? "(aucun)");
                if (resultat == ResultatDesistement.Desiste && bon is not null)
                    await _actions.DesisterAsync(bon, nomAncien ?? "Le livreur", identifiants.FirstOrDefault() ?? "");
            }

            MarquerTraites(lot);
            await db.SaveChangesAsync(ct);
            _log.LogInformation("Lot de {Nombre} message(s) : conversation {ConversationId} d'un livreur ayant un bon en cours, l'agent ne répond pas",
                lot.Count, conversation.Id);
            return;
        }

        // L'agent prend le lot en charge : les messages du client sont marqués comme lus (coches bleues).
        var messagerie = scope.ServiceProvider.GetRequiredService<IMessagerie>();
        await messagerie.MarquerLuAsync(commerce, conversation.NumeroClient,
            lot.Where(m => !string.IsNullOrEmpty(m.IdExterne)).Select(m => m.IdExterne!), ct);

        // Raison pour laquelle le client reçoit le message d'attente au lieu d'une réponse de l'agent (null = réponse normale).
        string? raisonAttente = null;
        string? texteReponse = null;
        // Message d'attente à envoyer s'il y a lieu (null = celui de la configuration).
        string? texteAttente = null;

        if (conversation.AttenteResponsable)
        {
            raisonAttente = "client déjà en attente du responsable";
        }
        else if (commerce.AgentEnPause)
        {
            raisonAttente = "agent en pause";
        }
        else
        {
            var quota = scope.ServiceProvider.GetRequiredService<ServiceQuota>();
            if (await quota.CompterUtilisesAsync(commerce.Id, ct) >= quota.Limite)
                raisonAttente = "quota atteint";
        }

        // Sans appel au LLM : on renvoie le dernier message d'attente de la conversation, donc dans la langue du client.
        if (raisonAttente is not null)
            texteAttente = await DernierTexteAttenteAsync(db, conversation.Id, ct);

        if (raisonAttente is null)
        {
            // Étape 1 : préparer le lot. Étape 2 : répondre.
            // Si le LLM ou l'envoi échoue, l'exception remonte : c'est le mécanisme de nouvel essai qui prend le relais.
            var historique = await PreparerLotAsync(scope, db, conversation, lot, ct);
            var prompt = ConstructeurPrompt.Construire(commerce, telephoneClientConnu: Livraison.NumeroConnu(conversation) is not null);

            var llm = scope.ServiceProvider.GetRequiredService<IFournisseurLlm>();
            string reponse;
            var chrono = new Stopwatch();
            await _appelsLlm.WaitAsync(ct);
            try
            {
                chrono.Start();
                reponse = await llm.RepondreAsync(prompt, historique, ct);
            }
            finally
            {
                _appelsLlm.Release();
            }

            // Une ligne par appel, pour surveiller le coût : des tailles et une durée, jamais le contenu des messages ni des images.
            var images = historique.SelectMany(m => m.Images ?? Array.Empty<ImageLlm>()).ToList();
            _log.LogInformation(
                "Appel LLM pour un lot de {Nombre} message(s) : prompt de {CaracteresPrompt} caractères, {NombreMessages} message(s) envoyé(s) ({CaracteresMessages} caractères), {NombreImages} image(s) ({OctetsImages} octet(s)), réponse de {CaracteresReponse} caractères, {Millisecondes} ms",
                lot.Count, prompt.Length, historique.Count, historique.Sum(m => m.Texte.Length),
                images.Count, images.Sum(i => (long)i.DonneesBase64.Length / 4 * 3), reponse?.Length ?? 0, chrono.ElapsedMilliseconds);

            if (string.IsNullOrWhiteSpace(reponse))
                raisonAttente = "réponse impossible";
            else if (reponse.Contains(Livraison.MarqueurAnnulation, StringComparison.OrdinalIgnoreCase))
            {
                // Le client annule sa livraison : les bons de sa conversation sont fermés, le groupe (et le livreur s'il y en a un) est prévenu.
                var annules = _bons.AnnulerParClient(conversation.Id);
                if (annules.Count == 0)
                {
                    // Aucun bon actif connu (déjà expiré, déjà annulé ou application redémarrée) : on ne confirme rien, le commerçant prend la main.
                    raisonAttente = "annulation sans bon actif connu";
                }
                else
                {
                    foreach (var (bon, avant) in annules)
                        await _actions.AnnulerParClientAsync(bon, avant);
                    texteReponse = TexteApresMarqueur(reponse, Livraison.MarqueurAnnulation) ?? Livraison.MessageAnnulationParDefaut;
                }
            }
            else if (reponse.Contains("[RESPONSABLE]", StringComparison.OrdinalIgnoreCase))
            {
                raisonAttente = "demande de responsable";
                texteAttente = ExtraireMessageAttente(reponse); // le texte qui suit le marqueur, ou null s'il est vide
            }
            else if (reponse.Contains(Livraison.Marqueur, StringComparison.OrdinalIgnoreCase))
            {
                // Demande de livraison complète : le bon est diffusé dans le groupe des livreurs, le client reçoit la confirmation.
                // Si le bon ne peut pas être établi (groupe absent, champ vide), on passe la main au commerçant.
                texteReponse = await EnvoyerBonAsync(messagerie, conversation, Livraison.ExtraireGroupe(commerce.FicheCommerce), reponse, ct);
                if (texteReponse is null) raisonAttente = "livraison impossible";
            }
            else
                texteReponse = reponse;
        }

        await RepondreAsync(messagerie, db, conversation, lot, raisonAttente, texteReponse, texteAttente, ct);
    }

    // Diffuse le bon de livraison dans le groupe des livreurs. Retourne le message de confirmation à envoyer au client,
    // ou null si le bon n'a pas pu être établi (le commerçant prend alors la main).
    // Le bon est gardé en mémoire (BonsOuverts) : le premier livreur qui répond « Je prends » l'obtient (voir WebhookController).
    // Une erreur d'envoi à WhatsApp remonte : c'est le mécanisme de nouvel essai du lot qui prend le relais.
    // Journal : jamais d'adresse, de numéro ni de contenu.
    private async Task<string?> EnvoyerBonAsync(
        IMessagerie messagerie, Conversation conversation, string? groupe, string reponse, CancellationToken ct)
    {
        var demande = Livraison.LireDemande(reponse);
        if (demande is null || !demande.Complete)
        {
            _log.LogWarning("Livraison (conversation {ConversationId}) : bloc [LIVRAISON] incomplet, le commerçant prend la main", conversation.Id);
            return null;
        }

        if (groupe is null)
        {
            _log.LogWarning("Livraison (conversation {ConversationId}) : aucune ligne « GROUPE | ...@g.us » dans la fiche du commerce, le commerçant prend la main", conversation.Id);
            return null;
        }

        var message = string.IsNullOrWhiteSpace(demande.MessageClient) ? Livraison.MessageClientParDefaut : demande.MessageClient;

        // Même bon déjà diffusé il y a moins de 10 minutes : on ne le rediffuse pas, le client reçoit seulement la confirmation.
        var maintenant = DateTime.UtcNow;
        foreach (var ancien in _bonsEnvoyes.Where(b => maintenant - b.Value > DureeAntiDoublonBon).Select(b => b.Key).ToList())
            _bonsEnvoyes.TryRemove(ancien, out _);

        var cle = conversation.Id + "|" + Livraison.Empreinte(demande);
        if (_bonsEnvoyes.ContainsKey(cle))
        {
            _log.LogInformation("Livraison (conversation {ConversationId}) : bon déjà diffusé, pas de doublon", conversation.Id);
            return message;
        }

        var dateLocale = _heure.Locale(maintenant);
        var code = Livraison.NouveauCode(dateLocale);
        var bonComplet = Livraison.FormaterBon(demande, conversation.Commerce, conversation, dateLocale, code);
        var bonGroupe = Livraison.FormaterBonGroupe(demande, conversation.Commerce, dateLocale, code, (int)_bons.Duree.TotalMinutes);

        // Le bon est enregistré AVANT l'envoi : un livreur très rapide ne doit pas arriver avant lui.
        _bons.Ajouter(code, conversation.CommerceId, conversation.Id, groupe, bonComplet, bonGroupe);
        try
        {
            var idMessage = await messagerie.EnvoyerTexteAsync(conversation.Commerce, groupe, bonGroupe, ct);
            _bons.DefinirIdMessage(code, idMessage);
        }
        catch
        {
            _bons.Retirer(code); // rien n'est parti : le nouvel essai du lot créera un nouveau bon
            throw;
        }
        _bonsEnvoyes[cle] = maintenant;

        _log.LogInformation("Livraison (conversation {ConversationId}) : bon {Code} diffusé dans le groupe des livreurs", conversation.Id, code);
        return message;
    }

    // Le texte qui suit un marqueur (300 caractères au plus), ou null s'il est vide.
    private static string? TexteApresMarqueur(string reponse, string marqueur)
    {
        var texte = reponse.Replace(marqueur, " ", StringComparison.OrdinalIgnoreCase).Trim();
        if (texte.Length == 0) return null;
        return texte.Length > 300 ? texte[..300].TrimEnd() : texte;
    }

    // Retire le marqueur [RESPONSABLE] de la réponse du LLM : le texte restant (nettoyé, 300 caractères au plus)
    // est le message d'attente. Retourne null s'il est vide.
    private static string? ExtraireMessageAttente(string reponse)
    {
        var texte = Regex.Replace(reponse, @"\[RESPONSABLE\]", " ", RegexOptions.IgnoreCase);
        texte = Regex.Replace(texte, @"\s+", " ").Trim();
        if (texte.Length > MaxCaracteresAttente) texte = texte[..MaxCaracteresAttente].TrimEnd();
        return texte.Length == 0 ? null : texte;
    }

    // Texte du dernier message d'attente envoyé dans la conversation, ou null s'il n'y en a pas encore.
    private static Task<string?> DernierTexteAttenteAsync(AppDbContext db, Guid conversationId, CancellationToken ct) =>
        db.Messages
            .Where(m => m.ConversationId == conversationId && m.EstMessageAttente)
            .OrderByDescending(m => m.DateMessage)
            .Select(m => m.Texte)
            .FirstOrDefaultAsync(ct);

    // Préparation du lot : transcription des vocaux, lecture des images, puis historique pour le LLM.
    // Retourne l'historique envoyé au LLM, du plus ancien au plus récent, jusqu'au dernier message du lot inclus.
    private async Task<List<MessageLlm>> PreparerLotAsync(IServiceScope scope, AppDbContext db, Conversation conversation, List<Message> lot, CancellationToken ct)
    {
        // Un vocal déjà transcrit (Texte rempli) n'est jamais retranscrit ; un vocal trop long n'est pas écouté.
        var aTranscrire = lot
            .Where(m => m.TypeContenu == TypeContenu.Vocal && string.IsNullOrWhiteSpace(m.Texte) && !EstTropLong(m.DureeSecondes))
            .ToList();

        if (aTranscrire.Count > 0)
        {
            var transcripteur = scope.ServiceProvider.GetRequiredService<ITranscripteur>();
            foreach (var vocal in aTranscrire)
            {
                var texte = await TranscrireVocalAsync(transcripteur, vocal, conversation.CommerceId, ct);
                if (texte is null || !ContientDuTexte(texte)) continue; // inaudible : Texte reste vide

                vocal.Texte = texte;
                await db.SaveChangesAsync(ct);
                // Le commerçant voit la transcription apparaître.
                await _notificateur.ConversationMiseAJourAsync(conversation.CommerceId, conversation.Id);
            }
        }

        var images = await ChargerImagesAsync(lot, conversation.CommerceId, ct);
        // Borne de l'historique : Position (ordre d'insertion) du dernier message du lot.
        var positionDernierDuLot = lot.Max(m => m.Position);
        return await ChargerHistoriqueAsync(db, conversation.Id, positionDernierDuLot, images, ct);
    }

    // Lit les images et stickers du lot (jamais ceux de l'historique). Les plus récents d'abord : au-delà de
    // MaxImagesParAppel images transmises, les autres sont seulement citées dans le texte.
    private async Task<ImagesLot> ChargerImagesAsync(List<Message> lot, Guid commerceId, CancellationToken ct)
    {
        var resultat = new ImagesLot(new(), new(), new());

        foreach (var m in lot.Where(m => m.TypeContenu is TypeContenu.Image or TypeContenu.Sticker).OrderByDescending(m => m.Position))
        {
            if (resultat.Envoyees.Count >= MaxImagesParAppel)
            {
                resultat.NonTransmises.Add(m.Id);
                continue;
            }

            var image = await LireImageAsync(m, commerceId, ct);
            if (image is null) resultat.Illisibles.Add(m.Id);
            else resultat.Envoyees[m.Id] = image;
        }

        return resultat;
    }

    // Lit et encode une image. Retourne null si elle est inutilisable (format refusé, fichier introuvable ou trop gros) :
    // elle est alors citée comme « illisible », sans faire échouer le lot. Journal : jamais le contenu ni le chemin.
    private async Task<ImageLlm?> LireImageAsync(Message m, Guid commerceId, CancellationToken ct)
    {
        var mime = (m.MediaMime ?? "").Split(';')[0].Trim().ToLowerInvariant();
        if (!FormatsImage.Contains(mime))
        {
            _log.LogWarning("Image {Id} : format non pris en charge ({Mime}), citée comme illisible", m.Id, mime.Length == 0 ? "(absent)" : mime);
            return null;
        }

        string donnees;
        try
        {
            using var flux = await _medias.OuvrirAsync(commerceId, m.MediaChemin, ct);
            if (flux is null)
            {
                _log.LogWarning("Image {Id} : fichier introuvable, citée comme illisible", m.Id);
                return null;
            }
            using var memoire = new MemoryStream();
            await flux.CopyToAsync(memoire, ct);
            donnees = Convert.ToBase64String(memoire.ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Image {Id} : lecture impossible ({Erreur}), citée comme illisible", m.Id, ex.GetType().Name);
            return null;
        }

        if (donnees.Length > MaxBase64Image)
        {
            _log.LogWarning("Image {Id} : trop volumineuse pour le LLM, citée comme illisible", m.Id);
            return null;
        }

        return new ImageLlm(mime, donnees);
    }

    // Texte d'une image ou d'un sticker tel que le LLM le reçoit (construit à la volée, jamais stocké).
    // Hors lot, l'image n'est dans aucun des ensembles : seule la mention est envoyée, sans les données.
    private static string TexteMediaPourLlm(TypeContenu type, string? legende, Guid id, ImagesLot images)
    {
        if (type == TypeContenu.Sticker) return "[Le client a envoyé un sticker]";

        var mention = images.Illisibles.Contains(id) ? "[Le client a envoyé une image illisible]"
            : images.NonTransmises.Contains(id) ? "[Le client a envoyé une autre image non transmise]"
            : "[Le client a envoyé une image]";
        return string.IsNullOrWhiteSpace(legende) ? mention : mention + " " + legende.Trim();
    }

    // Transcrit un vocal : un second essai immédiat si l'appel échoue. Retourne null si le vocal reste intranscriptible
    // (fichier introuvable ou deux échecs) : il est alors traité comme inaudible, sans faire échouer le lot.
    // Journal : durée, taille, temps d'appel. Jamais le texte ni le contenu.
    private async Task<string?> TranscrireVocalAsync(ITranscripteur transcripteur, Message vocal, Guid commerceId, CancellationToken ct)
    {
        byte[] audio;
        using (var flux = await _medias.OuvrirAsync(commerceId, vocal.MediaChemin, ct))
        {
            if (flux is null)
            {
                _log.LogWarning("Vocal {Id} : fichier introuvable, considéré comme inaudible", vocal.Id);
                return null;
            }
            using var memoire = new MemoryStream();
            await flux.CopyToAsync(memoire, ct);
            audio = memoire.ToArray();
        }

        for (var essai = 1; essai <= 2; essai++)
        {
            var chrono = Stopwatch.StartNew();
            try
            {
                var texte = await transcripteur.TranscrireAsync(audio, vocal.MediaMime ?? "audio/ogg", ct);
                _log.LogInformation("Transcription du vocal {Id} : durée {Duree} s, {Octets} octet(s), appel de {Millisecondes} ms",
                    vocal.Id, vocal.DureeSecondes?.ToString() ?? "(inconnue)", audio.Length, chrono.ElapsedMilliseconds);
                return (texte ?? "").Trim();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) // un délai dépassé n'est pas un arrêt de l'application
            {
                _log.LogWarning("Transcription du vocal {Id} impossible (essai {Essai}/2, {Millisecondes} ms) : {Erreur}",
                    vocal.Id, essai, chrono.ElapsedMilliseconds, ex.Message);
            }
        }

        return null;
    }

    private bool EstTropLong(int? dureeSecondes) => dureeSecondes > _transcription.DureeMaxSecondes;

    // Une transcription faite seulement de ponctuation ou d'espaces compte comme « inaudible ».
    private static bool ContientDuTexte(string? texte) => texte is not null && texte.Any(char.IsLetterOrDigit);

    // Texte d'un vocal tel que le LLM le reçoit (construit à la volée, jamais stocké).
    private string TexteVocalPourLlm(string? transcription, int? dureeSecondes)
    {
        if (EstTropLong(dureeSecondes)) return "[Message vocal trop long, non écouté]";
        if (!ContientDuTexte(transcription)) return "[Message vocal inaudible, la transcription a échoué ou est vide]";
        return "[Message vocal, transcription automatique] " + transcription!.Trim();
    }

    // Découpe un texte en bulles WhatsApp sur les lignes vides. Au-delà de Humain:NombreMaxBulles, le reste
    // est regroupé (à la ligne) dans la dernière bulle : le texte rejoint par des lignes vides se redécoupe à l'identique.
    private List<string> DecouperEnBulles(string texte)
    {
        var parties = Regex.Split(texte.Trim(), @"(?:\r?\n[ \t]*){2,}")
            .Select(p => p.Trim()).Where(p => p.Length > 0).ToList();

        var max = Math.Max(1, _config.GetValue("Humain:NombreMaxBulles", 3));
        if (parties.Count > max)
        {
            var reste = string.Join("\n", parties.Skip(max - 1));
            parties = parties.Take(max - 1).Append(reste).ToList();
        }
        return parties;
    }

    // Temps de « frappe » d'une bulle : proportionnel à sa longueur, entre un minimum et un maximum.
    private TimeSpan DelaiEcriture(int caracteres)
    {
        var minimum = _config.GetValue("Humain:DelaiMinimumSecondes", 3) * 1000;
        var parCaractere = _config.GetValue("Humain:MillisecondesParCaractere", 45);
        var maximum = _config.GetValue("Humain:DelaiMaximumSecondes", 10) * 1000;
        return TimeSpan.FromMilliseconds(Math.Min(Math.Max(minimum, caracteres * parCaractere), maximum));
    }

    // Envoie le texte en bulles : « en train d'écrire », pause, envoi. Avant chaque bulle, le mode de la conversation est relu
    // en base : si le commerçant a pris la main (mode Humain), les bulles restantes ne partent pas.
    // Une erreur avant la première bulle remonte (le lot sera réessayé). Après, elle n'est pas relancée : ce qui est parti
    // ne doit pas partir deux fois, l'appelant enregistre le texte réellement envoyé.
    private async Task<EnvoiBulles> EnvoyerEnBullesAsync(
        IMessagerie messagerie, AppDbContext db, Conversation conversation, string texte, CancellationToken ct)
    {
        var commerce = conversation.Commerce;
        var bulles = DecouperEnBulles(texte);
        var envoi = new EnvoiBulles();

        foreach (var bulle in bulles)
        {
            try
            {
                await messagerie.IndiquerEcritureAsync(commerce, conversation.NumeroClient, ct);
                await Task.Delay(DelaiEcriture(bulle.Length), ct);

                // Lecture directe de la colonne : l'entité suivie par ce contexte ne verrait pas le changement.
                var mode = await db.Conversations.Where(c => c.Id == conversation.Id).Select(c => c.Mode).FirstAsync(ct);
                if (mode == ModeConversation.Humain)
                {
                    envoi.InterrompuParCommercant = true;
                    break;
                }

                var id = await messagerie.EnvoyerTexteAsync(commerce, conversation.NumeroClient, bulle, ct);
                if (envoi.Envoyees.Count == 0)
                {
                    envoi.IdPremier = id;
                    envoi.DateEnvoi = DateTime.UtcNow;
                }
                envoi.Envoyees.Add(bulle);
            }
            catch (Exception ex) when (envoi.Envoyees.Count > 0)
            {
                _log.LogWarning("Envoi interrompu après {Envoyees} bulle(s) sur {Total} (conversation {ConversationId}) : {Erreur}",
                    envoi.Envoyees.Count, bulles.Count, conversation.Id, ex.Message);
                break;
            }
        }

        if (envoi.InterrompuParCommercant)
            _log.LogInformation("Conversation {ConversationId} : le commerçant a pris la main, {Envoyees} bulle(s) sur {Total} envoyée(s)",
                conversation.Id, envoi.Envoyees.Count, bulles.Count);

        return envoi;
    }

    // Envoi de la réponse (ou du message d'attente), enregistrement du message sortant, marquage du lot, notification.
    private async Task RepondreAsync(
        IMessagerie messagerie, AppDbContext db, Conversation conversation, List<Message> lot,
        string? raisonAttente, string? texteReponse, string? texteAttente, CancellationToken ct)
    {
        var commerce = conversation.Commerce;

        // Si des bulles sont parties, l'enregistrement doit aboutir même si l'application s'arrête.
        var ctSauvegarde = ct;

        if (texteReponse is not null)
        {
            var envoi = await EnvoyerEnBullesAsync(messagerie, db, conversation, texteReponse, ct);
            if (envoi.Envoyees.Count > 0) ctSauvegarde = CancellationToken.None;

            // Une réponse = un seul message en base, avec le texte réellement envoyé ; le lot est marqué traité avec lui.
            if (envoi.Envoyees.Count > 0)
            {
                db.Messages.Add(new Message
                {
                    ConversationId = conversation.Id,
                    IdExterne = envoi.IdPremier,
                    Sens = SensMessage.Sortant,
                    Texte = envoi.Texte,
                    DateMessage = envoi.DateEnvoi,
                    Traite = true,
                    EnvoyeParCommercant = false,
                    EstMessageAttente = false
                });
                conversation.DateDernierMessage = envoi.DateEnvoi;
            }
            MarquerTraites(lot);
            await db.SaveChangesAsync(ctSauvegarde);

            _log.LogInformation("Lot de {Nombre} message(s) traité : {Suite} (conversation {ConversationId})", lot.Count,
                envoi.Envoyees.Count > 0 ? $"réponse envoyée en {envoi.Envoyees.Count} bulle(s)" : "aucune bulle envoyée, le commerçant a pris la main",
                conversation.Id);
            await _notificateur.ConversationMiseAJourAsync(commerce.Id, conversation.Id);
            return;
        }

        // Chemin « attente » : la conversation devient « À traiter », et le client reçoit le message d'attente
        // sauf s'il en a déjà reçu un depuis moins de DelaiMinimumSecondes (WhatsApp n'aime pas les textes répétés).
        var delai = _config.GetValue("Escalade:DelaiMinimumSecondes", 60);
        var dernierAttente = await db.Messages
            .Where(m => m.ConversationId == conversation.Id && m.EstMessageAttente)
            .OrderByDescending(m => m.DateMessage)
            .Select(m => (DateTime?)m.DateMessage)
            .FirstOrDefaultAsync(ct);

        var dejaPrevenu = delai > 0 && dernierAttente is not null && (DateTime.UtcNow - dernierAttente.Value).TotalSeconds < delai;
        var interrompu = false;
        if (!dejaPrevenu)
        {
            if (string.IsNullOrWhiteSpace(texteAttente))
                texteAttente = _config["Escalade:MessageAttente"];
            if (string.IsNullOrWhiteSpace(texteAttente))
                texteAttente = MessageAttenteParDefaut;

            var envoi = await EnvoyerEnBullesAsync(messagerie, db, conversation, texteAttente, ct);
            interrompu = envoi.InterrompuParCommercant;
            if (envoi.Envoyees.Count > 0)
            {
                ctSauvegarde = CancellationToken.None;
                db.Messages.Add(new Message
                {
                    ConversationId = conversation.Id,
                    IdExterne = envoi.IdPremier,
                    Sens = SensMessage.Sortant,
                    Texte = envoi.Texte,
                    DateMessage = envoi.DateEnvoi,
                    Traite = true,
                    EnvoyeParCommercant = false,
                    EstMessageAttente = true
                });
                conversation.DateDernierMessage = envoi.DateEnvoi;
            }
        }

        // « À traiter », sauf si le commerçant a pris la main pendant l'envoi (il a déjà pris la conversation en charge).
        if (!interrompu) conversation.AttenteResponsable = true;

        MarquerTraites(lot);
        await db.SaveChangesAsync(ctSauvegarde);

        _log.LogInformation("Lot de {Nombre} message(s) traité : {Raison}, {Suite} (conversation {ConversationId})",
            lot.Count, raisonAttente,
            dejaPrevenu ? "message d'attente déjà envoyé récemment" : interrompu ? "envoi interrompu, le commerçant a pris la main" : "message d'attente envoyé",
            conversation.Id);

        // La conversation est passée « À traiter » (et le message d'attente a pu partir).
        await _notificateur.ConversationMiseAJourAsync(commerce.Id, conversation.Id);
    }

    private static void MarquerTraites(IEnumerable<Message> lot)
    {
        foreach (var m in lot) m.Traite = true;
    }

    // Les derniers messages de la conversation, du plus ancien au plus récent, jusqu'au dernier message du lot inclus.
    // On s'arrête là (Position <= positionDernierDuLot) : un message arrivé après sera traité dans le lot suivant.
    // L'API Anthropic exige que la liste commence par un message "user" et alterne les rôles.
    private async Task<List<MessageLlm>> ChargerHistoriqueAsync(AppDbContext db, Guid conversationId, long positionDernierDuLot, ImagesLot images, CancellationToken ct)
    {
        var nombre = Math.Max(1, _llmOptions.NombreMessagesHistorique);

        var lignes = await db.Messages
            .Where(m => m.ConversationId == conversationId && m.Position <= positionDernierDuLot)
            .OrderByDescending(m => m.Position)
            .Take(nombre)
            .Select(m => new { m.Id, m.Sens, m.Texte, m.TypeContenu, m.DureeSecondes })
            .ToListAsync(ct);
        lignes.Reverse(); // du plus ancien au plus récent

        var resultat = new List<MessageLlm>();
        foreach (var ligne in lignes)
        {
            // Un vocal, une image ou un sticker client est toujours annoncé comme tel ; pour les autres messages, l'API refuse un texte vide.
            var entrant = ligne.Sens == SensMessage.Entrant;
            ImageLlm? image = null;
            string texte;
            if (entrant && ligne.TypeContenu == TypeContenu.Vocal)
            {
                texte = TexteVocalPourLlm(ligne.Texte, ligne.DureeSecondes);
            }
            else if (entrant && ligne.TypeContenu is TypeContenu.Image or TypeContenu.Sticker)
            {
                texte = TexteMediaPourLlm(ligne.TypeContenu, ligne.Texte, ligne.Id, images);
                images.Envoyees.TryGetValue(ligne.Id, out image); // null hors lot
            }
            else
            {
                texte = ligne.Texte;
            }
            if (string.IsNullOrWhiteSpace(texte)) continue;

            var role = ligne.Sens == SensMessage.Entrant ? "user" : "assistant";

            // La liste doit commencer par un message "user" : on retire les "assistant" en tête.
            if (resultat.Count == 0 && role == "assistant") continue;

            // Deux messages de même rôle à la suite sont fusionnés en un seul : c'est ce qui regroupe le lot
            // (textes concaténés, listes d'images concaténées).
            if (resultat.Count > 0 && resultat[^1].Role == role)
            {
                var precedent = resultat[^1];
                var imagesFusion = image is null ? precedent.Images : (precedent.Images ?? Array.Empty<ImageLlm>()).Append(image).ToList();
                resultat[^1] = precedent with { Texte = precedent.Texte + "\n" + texte, Images = imagesFusion };
            }
            else
            {
                resultat.Add(new MessageLlm(role, texte, image is null ? null : new List<ImageLlm> { image }));
            }
        }

        return resultat;
    }

    // Échec : on compte l'essai de chaque message du lot, puis on réessaie dans quelques secondes ou on abandonne le lot.
    // Retourne true si un nouvel essai est planifié. Ne lance jamais d'exception (sauf l'annulation à l'arrêt).
    private async Task<bool> GererEchecAsync(Guid conversationId, List<Guid> idsLot, Exception erreur, CancellationToken ct)
    {
        if (idsLot.Count == 0)
        {
            _log.LogError(erreur, "Erreur avant le chargement du lot de la conversation {ConversationId}", conversationId);
            return false;
        }

        try
        {
            // Nouveau scope : celui du traitement raté peut être dans un état douteux.
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var lot = await db.Messages.Where(m => idsLot.Contains(m.Id)).ToListAsync(ct);
            if (lot.Count == 0)
            {
                _log.LogError(erreur, "Erreur sur le lot de la conversation {ConversationId}, messages introuvables en base", conversationId);
                return false;
            }

            foreach (var m in lot) m.NombreEssais++;
            var essais = lot.Max(m => m.NombreEssais);

            if (essais < MaxEssais)
            {
                await db.SaveChangesAsync(ct);
                _log.LogWarning(erreur, "Échec du lot de {Nombre} message(s) (essai {Essai}/{Max}) : nouvel essai dans {Secondes} s",
                    lot.Count, essais, MaxEssais, DelaiNouvelEssai.TotalSeconds);

                // Sans attendre. Un seul message est remis dans la file : le planificateur reprendra tout le lot.
                _ = ReenfilerApresDelaiAsync(idsLot[0], ct);
                return true;
            }

            MarquerTraites(lot); // on ne le retentera plus
            await db.SaveChangesAsync(ct);
            _log.LogError(erreur, "Lot de {Nombre} message(s) abandonné après {Max} essais", lot.Count, MaxEssais);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Si même ça échoue (base inaccessible ?), le lot reste non traité :
            // il sera ré-enfilé au prochain démarrage.
            _log.LogError(ex, "Impossible d'enregistrer l'échec du lot de la conversation {ConversationId} (erreur d'origine : {Erreur})",
                conversationId, erreur.Message);
            return false;
        }
    }

    private async Task ReenfilerApresDelaiAsync(Guid idMessage, CancellationToken ct)
    {
        try
        {
            await Task.Delay(DelaiNouvelEssai, ct);
            _file.Enfiler(idMessage);
        }
        catch (OperationCanceledException)
        {
            // Arrêt pendant l'attente : les messages sont encore non traités en base,
            // ils seront ré-enfilés au prochain démarrage.
        }
    }
}
