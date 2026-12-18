using Agent24.Data;
using Agent24.Models;
using Microsoft.EntityFrameworkCore;

namespace Agent24.Services;

/// <summary>
/// Écrit au client d'une livraison (bon pris, bon expiré) : envoi WhatsApp, enregistrement dans la conversation,
/// mise à jour de l'écran du commerçant. Enregistré en scoped (utilise le DbContext).
/// </summary>
public class MessagesLivraison
{
    private readonly AppDbContext _db;
    private readonly IMessagerie _messagerie;
    private readonly NotificateurConversations _notificateur;
    private readonly ILogger<MessagesLivraison> _log;

    public MessagesLivraison(AppDbContext db, IMessagerie messagerie, NotificateurConversations notificateur, ILogger<MessagesLivraison> log)
    {
        _db = db;
        _messagerie = messagerie;
        _notificateur = notificateur;
        _log = log;
    }

    /// <summary>
    /// Envoie un texte au client de la conversation. Avec attenteResponsable, la conversation passe « À traiter » :
    /// le commerçant reprend la main (même effet que [RESPONSABLE]). Un échec d'envoi est journalisé, jamais levé.
    /// </summary>
    public async Task PrevenirClientAsync(Guid conversationId, string texte, bool attenteResponsable, CancellationToken ct = default)
    {
        var conversation = await _db.Conversations.Include(c => c.Commerce).FirstOrDefaultAsync(c => c.Id == conversationId, ct);
        if (conversation is null) return;

        string? idExterne = null;
        var envoye = false;
        try
        {
            idExterne = await _messagerie.EnvoyerTexteAsync(conversation.Commerce, conversation.NumeroClient, texte, ct);
            envoye = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Livraison (conversation {ConversationId}) : message au client impossible ({Erreur})", conversationId, ex.Message);
        }

        var maintenant = DateTime.UtcNow;
        if (envoye)
        {
            _db.Messages.Add(new Message
            {
                ConversationId = conversation.Id,
                IdExterne = idExterne,
                Sens = SensMessage.Sortant,
                Texte = texte,
                DateMessage = maintenant,
                Traite = true,
                EnvoyeParCommercant = false,
                EstMessageAttente = attenteResponsable
            });
            conversation.DateDernierMessage = maintenant;
        }
        if (attenteResponsable) conversation.AttenteResponsable = true;

        await _db.SaveChangesAsync(CancellationToken.None);
        await _notificateur.ConversationMiseAJourAsync(conversation.CommerceId, conversation.Id);
    }
}
