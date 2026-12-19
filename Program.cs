using Agent24.Data;
using Agent24.Hubs;
using Agent24.Models;
using Agent24.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllersWithViews(o =>
{
    // Toute action de contrôleur exige un utilisateur connecté, sauf celles marquées [AllowAnonymous]
    // (comptes, page d'erreur, webhook). Ce filtre ne touche ni aux fichiers statiques ni à /health.
    var politiqueConnecte = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    o.Filters.Add(new AuthorizeFilter(politiqueConnecte));

    // Chaque POST doit porter un jeton anti-falsification (les formulaires Razor l'ajoutent tout seuls),
    // sauf les actions marquées [IgnoreAntiforgeryToken] (le webhook wuzapi).
    o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());

    // Pages sans cache (navigateur ou proxy) : après déconnexion, le bouton Retour ne ré-affiche pas
    // les conversations ni le QR code d'un commerçant sur un appareil partagé.
    o.Filters.Add(new ResponseCacheAttribute { NoStore = true, Location = ResponseCacheLocation.None });
});

// Base de données PostgreSQL (Supabase). La chaîne de connexion "Defaut" n'est jamais dans un fichier versionné :
// elle vient du secret Codespaces / de la variable d'environnement ConnectionStrings__Defaut (ou des user-secrets en local).
var chaineConnexion = builder.Configuration.GetConnectionString("Defaut");
if (string.IsNullOrWhiteSpace(chaineConnexion))
{
    Console.Error.WriteLine(
        "ERREUR : ConnectionStrings:Defaut manquante. Définissez la variable d'environnement ConnectionStrings__Defaut " +
        "(secret Codespaces en développement, variable d'environnement sur Render) avec la chaîne de connexion PostgreSQL. " +
        "L'application s'arrête.");
    Environment.Exit(1);
    return;
}

builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseNpgsql(chaineConnexion, npgsql =>
    {
        // Le journal des migrations est rangé avec les tables de l'application, dans le schéma « app ».
        npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "app");
        // Coupure réseau passagère vers la base : 3 essais avant d'abandonner.
        // Conséquence : toute transaction manuelle doit passer par CreateExecutionStrategy() (voir CompteController).
        npgsql.EnableRetryOnFailure(3);
    }));

// Comptes (ASP.NET Core Identity, sans l'interface Razor Pages fournie : nos propres pages /Compte/...).
builder.Services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(o =>
    {
        o.Password.RequiredLength = 8;
        // Seule règle : 8 caractères minimum (annoncée sur la page d'inscription).
        o.Password.RequireNonAlphanumeric = false;
        o.Password.RequireDigit = false;
        o.Password.RequireLowercase = false;
        o.Password.RequireUppercase = false;

        o.User.RequireUniqueEmail = true;
        o.SignIn.RequireConfirmedEmail = false;    // pas de confirmation d'e-mail

        // Verrouillage après plusieurs échecs (utilisé par PasswordSignInAsync avec lockoutOnFailure: true).
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    })
    .AddEntityFrameworkStores<AppDbContext>()
    .AddErrorDescriber<DescripteurErreursIdentity>(); // messages d'erreur Identity en français

// Clés de Data Protection en base (table app.DataProtectionKeys) : le disque de Render est éphémère, des clés rangées sur disque
// seraient perdues à chaque redémarrage et déconnecteraient tout le monde (cookies de connexion et jetons anti-falsification).
builder.Services.AddDataProtection()
    .SetApplicationName("Agent24")
    .PersistKeysToDbContext<AppDbContext>();

// Render place l'application derrière son proxy : on lit l'adresse du client (X-Forwarded-For) et le protocole d'origine
// (X-Forwarded-Proto : « https »). L'adresse du proxy varie, donc les listes de proxys connus sont vidées. Cela reste sûr tant que
// l'application n'est joignable que par le proxy de Render (le port du conteneur n'est pas exposé ailleurs).
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

builder.Services.ConfigureApplicationCookie(o =>
{
    o.LoginPath = "/Compte/Connexion";
    o.ExpireTimeSpan = TimeSpan.FromDays(14);
    o.SlidingExpiration = true;
    o.Cookie.HttpOnly = true;
    // Hors développement, le cookie de session n'est envoyé qu'en HTTPS (même derrière un proxy qui fait le HTTPS).
    o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
});

builder.Services.AddScoped<IServiceMessages, ServiceMessages>();

// Quota de messages gratuits (section "Quota" de appsettings.json).
builder.Services.AddScoped<ServiceQuota>();

// Commerce de l'utilisateur connecté : à utiliser dans les contrôleurs uniquement (jamais en arrière-plan).
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICommerceCourant, CommerceCourant>();

// Conversion des heures (stockées en UTC) vers le fuseau FuseauHoraire de appsettings.json, pour l'affichage.
builder.Services.AddSingleton<ConvertisseurHeure>();

// File en mémoire des messages à traiter + service d'arrière-plan qui la lit.
builder.Services.AddSingleton<FileMessages>();

// Traitement par lot : le planificateur regroupe les rafales, TraitementLot traite un lot (section "Rafales" de appsettings.json).
builder.Services.AddSingleton<TraitementLot>();
builder.Services.AddSingleton<PlanificateurRafales>();

// Fichiers reçus des clients (vocaux, images, stickers) : bucket privé compatible S3 (Supabase Storage), section "Medias"
// de appsettings.json. Les clés d'accès viennent des secrets Codespaces MEDIAS_ACCESS_KEY et MEDIAS_SECRET_KEY.
builder.Services.Configure<MediasOptions>(o =>
{
    builder.Configuration.GetSection("Medias").Bind(o);
    o.AccessKey = builder.Configuration["MEDIAS_ACCESS_KEY"] ?? "";
    o.SecretKey = builder.Configuration["MEDIAS_SECRET_KEY"] ?? "";
});
builder.Services.AddSingleton<IStockageMedias, StockageMediasS3>();

// Temps réel (SignalR fait partie d'ASP.NET Core) : le serveur prévient les navigateurs d'un commerce.
builder.Services.AddSignalR();
builder.Services.AddSingleton<NotificateurConversations>();
builder.Services.AddHostedService<TraitementMessagesService>();

// Livraison : bons diffusés dans le groupe des livreurs (en mémoire), surveillance de leur expiration, messages au client.
builder.Services.AddSingleton<BonsOuverts>();
builder.Services.AddScoped<MessagesLivraison>();
builder.Services.AddSingleton<ActionsBons>();
builder.Services.AddHostedService<SurveillanceBons>();

// wuzapi : le jeton admin et la clé HMAC viennent des secrets Codespaces
// WUZAPI_ADMIN_TOKEN et WUZAPI_HMAC_KEY.
builder.Services.Configure<WuzapiOptions>(o =>
{
    builder.Configuration.GetSection("Wuzapi").Bind(o);
    o.AdminToken = builder.Configuration["WUZAPI_ADMIN_TOKEN"] ?? "";
    o.HmacKey = builder.Configuration["WUZAPI_HMAC_KEY"] ?? "";
});
// LLM : "Claude" (Anthropic) ou "Nvidia" (API gratuite pour le développement), selon Llm:Fournisseur.
// Les clés viennent des secrets Codespaces ANTHROPIC_API_KEY et NVIDIA_API_KEY.
builder.Services.Configure<LlmOptions>(o =>
{
    builder.Configuration.GetSection("Llm").Bind(o);
    o.ApiKey = builder.Configuration["ANTHROPIC_API_KEY"] ?? "";
    o.NvidiaApiKey = builder.Configuration["NVIDIA_API_KEY"] ?? "";
});
if (builder.Configuration["Llm:Fournisseur"] == "Nvidia")
{
    builder.Services.AddHttpClient<IFournisseurLlm, NvidiaFournisseurLlm>(client =>
    {
        client.BaseAddress = new Uri("https://integrate.api.nvidia.com/v1/");
        client.Timeout = TimeSpan.FromSeconds(60); // l'API gratuite peut être plus lente
    });
}
else
{
    builder.Services.AddHttpClient<IFournisseurLlm, ClaudeFournisseurLlm>(client =>
    {
        client.BaseAddress = new Uri("https://api.anthropic.com/");
        client.Timeout = TimeSpan.FromSeconds(30);
    });
}
// Transcription des vocaux : API compatible OpenAI (Groq par défaut). La clé vient du secret Codespaces TRANSCRIPTION_API_KEY.
builder.Services.Configure<TranscriptionOptions>(o =>
{
    builder.Configuration.GetSection("Transcription").Bind(o);
    o.ApiKey = builder.Configuration["TRANSCRIPTION_API_KEY"] ?? "";
});
builder.Services.AddHttpClient<ITranscripteur, TranscripteurWhisper>((sp, client) =>
{
    var o = sp.GetRequiredService<IOptions<TranscriptionOptions>>().Value;
    client.BaseAddress = new Uri(o.BaseUrl.EndsWith('/') ? o.BaseUrl : o.BaseUrl + "/");
    client.Timeout = TimeSpan.FromSeconds(Math.Max(1, o.DelaiSecondes));
});
builder.Services.AddHttpClient<IMessagerie, WuzapiMessagerie>((sp, client) =>
{
    var o = sp.GetRequiredService<IOptions<WuzapiOptions>>().Value;
    client.BaseAddress = new Uri(o.BaseUrl);
    client.Timeout = TimeSpan.FromSeconds(10);
});

var app = builder.Build();

// Instancie le stockage des médias dès le démarrage : sa configuration est contrôlée et, si elle est incomplète, l'erreur est
// journalisée maintenant (sans aucun appel réseau). Un stockage mal configuré n'empêche jamais le site de démarrer.
try
{
    _ = app.Services.GetRequiredService<IStockageMedias>();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Stockage des médias indisponible : le site démarre sans les médias.");
}

// Au démarrage : applique les migrations.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();
}

// Au démarrage, on dit à wuzapi où envoyer les événements (webhook), pour chaque commerce qui a une session wuzapi.
// Si wuzapi n'est pas joignable, on journalise l'erreur sans arrêter l'application
// (un échec sur un commerce n'empêche pas de configurer les suivants).
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var messagerie = scope.ServiceProvider.GetRequiredService<IMessagerie>();

    var commerces = db.Commerces
        .AsNoTracking()
        .Where(c => c.TokenWuzapi != null && c.TokenWuzapi != "")
        .OrderBy(c => c.Id)
        .ToList();

    foreach (var commerce in commerces)
    {
        try
        {
            await messagerie.ConfigurerWebhookAsync(commerce);
            await messagerie.ConfigurerHmacAsync(commerce);
        }
        catch (Exception ex)
        {
            app.Logger.LogError(ex, "Impossible de configurer le webhook wuzapi au démarrage pour le commerce {CommerceId}", commerce.Id);
        }
    }
}

// Tout premier middleware : les suivants (HSTS, cookies, jetons anti-falsification) voient le vrai protocole (https) et la vraie adresse.
app.UseForwardedHeaders();

// Pas de UseHttpsRedirection : Render redirige déjà HTTP vers HTTPS à son entrée, et cette redirection casserait l'appel interne
// http://127.0.0.1 du webhook de wuzapi (même conteneur).
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

// En-têtes de sécurité sur toutes les réponses. Pas de Content-Security-Policy pour l'instant (SignalR et scripts inline existants).
app.Use(async (contexte, suivant) =>
{
    var enTetes = contexte.Response.Headers;
    enTetes["X-Content-Type-Options"] = "nosniff";
    enTetes["Referrer-Policy"] = "strict-origin-when-cross-origin";
    enTetes["X-Frame-Options"] = "DENY";
    await suivant();
});

// Pages d'erreur propres (404, etc.) : la page est rendue par /Vitrine/Erreur, le code HTTP reste le vrai.
app.UseStatusCodePagesWithReExecute("/Vitrine/Erreur", "?code={0}");

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();

// Hub SignalR (après l'authentification et l'autorisation) : seuls les comptes connectés peuvent s'y connecter.
app.MapHub<ConversationsHub>("/hubs/conversations");

// Vérification rapide que l'application tourne.
app.MapGet("/health", () => Results.Ok(new { statut = "ok" }));

// Santé de la base : test de connexion, 5 secondes au plus. Anonyme (UptimeRobot l'interroge pour garder Render et Supabase actifs).
// Aucun détail technique dans la réponse ni dans le journal. Le 503 porte un corps JSON : sans corps, UseStatusCodePagesWithReExecute
// le remplacerait par la page HTML d'erreur du site.
app.MapGet("/health/db", async Task<IResult> (AppDbContext db, CancellationToken ct) =>
{
    try
    {
        using var delai = CancellationTokenSource.CreateLinkedTokenSource(ct);
        delai.CancelAfter(TimeSpan.FromSeconds(5));

        if (await db.Database.CanConnectAsync(delai.Token))
            return Results.Ok(new { statut = "ok", @base = "ok" });
    }
    catch
    {
        // volontairement muet : ni exception ni chaîne de connexion dans la réponse ou le journal
    }

    return Results.Json(new { statut = "erreur", @base = "indisponible" }, statusCode: StatusCodes.Status503ServiceUnavailable);
});

// La racine du site (/) affiche la vitrine. Les autres adresses gardent la route par défaut (l'id, quand il y en a un,
// doit être un Guid : sinon la route ne correspond pas et la réponse est une 404, jamais une erreur 500) :
// /Home reste le tableau de bord, /Conversations, /Commerce, etc. ne changent pas.
// Pas de contrôleur par défaut dans la route suivante : sinon Home/Index s'écrirait « / » (boucle de redirection).
app.MapControllerRoute(
    name: "racine",
    pattern: "",
    defaults: new { controller = "Vitrine", action = "Accueil" })
    .WithStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller}/{action=Index}/{id:guid?}")
    .WithStaticAssets();

app.Run();
