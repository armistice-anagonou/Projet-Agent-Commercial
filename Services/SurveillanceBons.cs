using Agent24.Data;
using Microsoft.EntityFrameworkCore;

namespace Agent24.Services;

/// <summary>
/// Toutes les 30 secondes, cherche les bons que personne n'a pris dans le délai : le groupe est prévenu,
/// le client reçoit un message d'attente et la conversation passe « À traiter » pour le commerçant.
/// </summary>
public class SurveillanceBons : BackgroundService
{
    private const string MessageClientExpire =
        "Aucun livreur n'a pu prendre votre demande pour le moment. Le responsable va vous écrire très vite pour vous aider. / " +
        "No driver was available for your request yet. The manager will write to you very shortly.";

    private readonly BonsOuverts _bons;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SurveillanceBons> _log;

    public SurveillanceBons(BonsOuverts bons, IServiceScopeFactory scopes, ILogger<SurveillanceBons> log)
    {
        _bons = bons;
        _scopes = scopes;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            foreach (var bon in _bons.ExtraireExpires())
            {
                try
                {
                    await TraiterExpirationAsync(bon, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning("Bon {Code} expiré : traitement impossible ({Erreur})", bon.Code, ex.Message);
                }
            }
        }
    }

    private async Task TraiterExpirationAsync(BonOuvert bon, CancellationToken ct)
    {
        _log.LogInformation("Bon {Code} expiré sans livreur (conversation {ConversationId})", bon.Code, bon.ConversationId);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var messagerie = scope.ServiceProvider.GetRequiredService<IMessagerie>();
        var messages = scope.ServiceProvider.GetRequiredService<MessagesLivraison>();

        var commerce = await db.Commerces.AsNoTracking().FirstOrDefaultAsync(c => c.Id == bon.CommerceId, ct);
        if (commerce is not null)
        {
            try
            {
                await messagerie.EnvoyerTexteAsync(commerce, bon.Groupe, $"⌛ Le bon *{bon.Code}* a expiré : personne ne l'a pris.", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("Bon {Code} expiré : message dans le groupe impossible ({Erreur})", bon.Code, ex.Message);
            }
        }

        await messages.PrevenirClientAsync(bon.ConversationId, MessageClientExpire, attenteResponsable: true, ct);
    }
}
