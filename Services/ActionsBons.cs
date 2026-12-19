using Agent24.Data;
using Microsoft.EntityFrameworkCore;

namespace Agent24.Services;

/// <summary>
/// Les messages qui suivent un changement d'état d'un bon (désistement du livreur, annulation par le client).
/// Singleton : chaque action ouvre son propre scope (base de données, WhatsApp), donc elle peut être appelée de n'importe où.
/// Aucune méthode ne lève d'exception : un échec d'envoi est journalisé (le changement d'état du bon est déjà fait).
/// Journal : jamais de contenu ni de numéro.
/// </summary>
public class ActionsBons
{
    private readonly IServiceScopeFactory _scopes;
    private readonly BonsOuverts _bons;
    private readonly ILogger<ActionsBons> _log;

    public ActionsBons(IServiceScopeFactory scopes, BonsOuverts bons, ILogger<ActionsBons> log)
    {
        _scopes = scopes;
        _bons = bons;
        _log = log;
    }

    /// <summary>
    /// Le livreur s'est désisté (le bon est déjà remis « ouvert » dans BonsOuverts) : le groupe reçoit de nouveau le bon,
    /// le livreur une confirmation en privé, le client est informé qu'on cherche un autre livreur.
    /// </summary>
    public async Task DesisterAsync(BonOuvert bon, string nomLivreur, string cibleLivreur)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var messagerie = scope.ServiceProvider.GetRequiredService<IMessagerie>();
            var messages = scope.ServiceProvider.GetRequiredService<MessagesLivraison>();

            var commerce = await db.Commerces.AsNoTracking().FirstOrDefaultAsync(c => c.Id == bon.CommerceId);
            if (commerce is not null)
            {
                try
                {
                    var id = await messagerie.EnvoyerTexteAsync(commerce, bon.Groupe,
                        $"🔁 {nomLivreur} s'est désisté du bon *{bon.Code}*. Il est de nouveau disponible :\n\n{bon.TexteGroupe}");
                    _bons.DefinirIdMessage(bon.Code, id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning("Bon {Code} remis à disposition, mais message dans le groupe impossible ({Erreur})", bon.Code, ex.Message);
                }

                if (!string.IsNullOrWhiteSpace(cibleLivreur))
                {
                    try
                    {
                        await messagerie.EnvoyerTexteAsync(commerce, cibleLivreur,
                            $"✅ Vous êtes retiré du bon *{bon.Code}*. Il est de nouveau proposé aux autres livreurs. Merci de nous avoir prévenus.");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _log.LogWarning("Bon {Code} : confirmation de désistement au livreur impossible ({Erreur})", bon.Code, ex.Message);
                    }
                }
            }

            await messages.PrevenirClientAsync(bon.ConversationId,
                "Votre livreur n'est plus disponible pour votre livraison. Nous recherchons un autre livreur : vous serez prévenu dès qu'il en trouve un.",
                attenteResponsable: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Bon {Code} : désistement mal terminé ({Erreur})", bon.Code, ex.Message);
        }
    }

    /// <summary>
    /// Le client a annulé (le bon est déjà fermé dans BonsOuverts) : le groupe est prévenu, et le livreur aussi en privé
    /// si le bon était déjà pris. Le client reçoit la réponse de l'agent (envoyée par TraitementLot).
    /// </summary>
    public async Task AnnulerParClientAsync(BonOuvert bon, EtatBon etatAvant)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var messagerie = scope.ServiceProvider.GetRequiredService<IMessagerie>();

            var commerce = await db.Commerces.AsNoTracking().FirstOrDefaultAsync(c => c.Id == bon.CommerceId);
            if (commerce is null) return;

            try
            {
                await messagerie.EnvoyerTexteAsync(commerce, bon.Groupe, $"❌ Le client a annulé le bon *{bon.Code}*. Il n'est plus disponible.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("Bon {Code} annulé, mais message dans le groupe impossible ({Erreur})", bon.Code, ex.Message);
            }

            if (etatAvant == EtatBon.Pris && !string.IsNullOrWhiteSpace(bon.PreneurCible))
            {
                try
                {
                    await messagerie.EnvoyerTexteAsync(commerce, bon.PreneurCible,
                        $"❌ Le client a annulé le bon *{bon.Code}*. Inutile de vous déplacer. Merci.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning("Bon {Code} annulé, mais message au livreur impossible ({Erreur})", bon.Code, ex.Message);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Bon {Code} : annulation mal terminée ({Erreur})", bon.Code, ex.Message);
        }
    }
}
