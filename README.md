# 24Agent (code : Agent24)

Agent commercial conversationnel sur WhatsApp pour commerçants.
Le client écrit au numéro WhatsApp du commerce ; l'agent répond à partir de la fiche du commerce, et passe la main au commerçant
quand il ne sait pas répondre. Le commerçant suit tout depuis un espace web, en temps réel.

ASP.NET Core MVC (.NET 10) · EF Core + PostgreSQL (Npgsql) · Identity · SignalR · wuzapi (passerelle WhatsApp non officielle) · LLM Nvidia ou Claude.

> Ce dépôt vise pour l'instant un **déploiement de test**, à petite échelle, sur l'offre gratuite de Render et de Supabase.
> Pas à pas du déploiement : [DEPLOIEMENT.md](DEPLOIEMENT.md).

## Architecture

```
                      ┌───────────── Render (un seul service web, offre gratuite, Francfort) ─────────────┐
                      │  Un conteneur Docker, deux processus (lancés par docker/entrypoint.sh)            │
                      │                                                                                   │
  Navigateur ──HTTPS──┼──► Application ASP.NET Core  (0.0.0.0:$PORT, seul port exposé)                    │
                      │         ▲   │                                                                     │
                      │ webhook │   │ API REST (jeton)                                                    │
                      │ (HMAC)  │   ▼                                                                     │
  WhatsApp ◄──────────┼───►   wuzapi (127.0.0.1:8080, jamais exposé)                                      │
                      └───────────┬───────────────────────┬─────────────────────────┬─────────────────────┘
                                  │                       │                         │
                                  ▼                       ▼                         ▼
                      Supabase PostgreSQL        Supabase Storage (S3)      API du LLM (Nvidia ou Claude)
                      · schéma « app » :         · bucket privé « medias » : et API de transcription
                        données de l'application   vocaux, images, stickers   des vocaux (Groq)
                        + clés Data Protection
                      · wuzapi : sa session
                        WhatsApp et ses tables
```

- **Un seul conteneur** : l'application et wuzapi tournent côte à côte. wuzapi n'écoute que sur `127.0.0.1:8080` ; l'application
  l'appelle sur cette adresse et wuzapi lui envoie les événements WhatsApp par un webhook interne
  (`http://127.0.0.1:$PORT/webhook/wuzapi`), signé par une clé HMAC.
- **Rien n'est écrit sur le disque local** (le disque de Render est éphémère) : données et clés de connexion dans PostgreSQL,
  fichiers reçus dans Supabase Storage, session WhatsApp de wuzapi dans PostgreSQL.
- **Secrets** : uniquement par variables d'environnement, jamais dans un fichier versionné.
- **Identifiants** : tous des Guid (rien de devinable dans les adresses). `Message` garde en plus une colonne interne `Position`
  (ordre d'insertion), jamais exposée.
- **Démarrage du conteneur** : `docker/entrypoint.sh` lance wuzapi, attend (60 secondes au plus) qu'il réponde, puis lance l'application.
  Si l'un des deux s'arrête, l'autre est arrêté et le conteneur sort en erreur : Render le redémarre. L'arrêt (SIGTERM) est propre.
- **Au démarrage de l'application** : les migrations s'appliquent toutes seules, le webhook de chaque commerce est reconfiguré auprès de wuzapi
  et les messages reçus mais pas encore traités sont remis en file.

## Développement dans Codespaces

Le dossier `.devcontainer` décrit l'environnement (SDK .NET 10, Docker, outil `dotnet-ef`, ports 5119, 8080 et 10000).
Il est à conserver et à tenir à jour quand une variable d'environnement est ajoutée.

### 1. Secrets Codespaces

Crée les secrets (GitHub → Settings → Codespaces → Secrets) **avant** de créer le Codespace. Un secret créé ou modifié n'est pris en compte
qu'à la création du Codespace, ou après son arrêt puis son redémarrage. Ils sont lus comme variables d'environnement.

| Secret | Pour quoi |
|---|---|
| `ConnectionStrings__Defaut` | Base PostgreSQL de l'application (obligatoire : sans elle l'application refuse de démarrer) |
| `WUZAPI_ADMIN_TOKEN`, `WUZAPI_HMAC_KEY` | wuzapi et application (même valeur pour les deux) |
| `NVIDIA_API_KEY` (ou `ANTHROPIC_API_KEY`) | Modèle de langage |
| `TRANSCRIPTION_API_KEY` | Transcription des vocaux (Groq par défaut) |
| `MEDIAS_ACCESS_KEY`, `MEDIAS_SECRET_KEY`, `Medias__Endpoint`, `Medias__Region`, `Medias__Bucket` | Supabase Storage |
| `DB_HOST`, `DB_PORT`, `DB_USER`, `DB_PASSWORD`, `DB_NAME`, `DB_SSLMODE`, `WUZAPI_GLOBAL_ENCRYPTION_KEY` | Seulement pour tester le **conteneur** (wuzapi y stocke sa session dans PostgreSQL) |

Les valeurs et leur origine : voir le [tableau des variables](#variables-denvironnement).

### 2. Lancer wuzapi (développement)

```bash
docker compose -f wuzapi/docker-compose.yml up -d
```

wuzapi écoute sur le port 8080 et garde sa session dans `wuzapi/dbdata` (dossier ignoré par Git). Il appelle l'application sur
`http://host.docker.internal:5119/webhook/wuzapi` (réglage `Wuzapi:WebhookUrl` de `appsettings.json`).
Le fichier `wuzapi/docker-compose.yml` est réservé au développement : en production, wuzapi tourne dans le conteneur de l'application.

### 3. Lancer l'application

```bash
dotnet run
```

Les migrations s'appliquent au démarrage, dans le schéma PostgreSQL `app`. Ouvre le port 5119 :
`/` (vitrine), `/health` (doit afficher `{"statut":"ok"}`) et `/health/db`.

### 4. Migrations

Après une modification d'un modèle ou de `Data/AppDbContext.cs` :

```bash
dotnet ef migrations add NomDeLaMigration
```

La migration est ensuite appliquée au prochain démarrage de l'application (`Database.Migrate()`), ce qui est aussi le cas sur Render.
Le journal des migrations (`__EFMigrationsHistory`) est rangé dans le schéma `app`. Ne modifie jamais une migration déjà déployée : ajoutes-en une nouvelle.

### 5. Tester le conteneur (comme sur Render)

```bash
docker build -t agent24 .

docker run --rm --name agent24 --memory=512m -p 10000:10000 \
  -e PORT=10000 \
  -e DB_HOST -e DB_PORT -e DB_USER -e DB_NAME -e DB_SSLMODE \
  -e DB_PASSWORD -e WUZAPI_GLOBAL_ENCRYPTION_KEY \
  -e WUZAPI_ADMIN_TOKEN -e WUZAPI_HMAC_KEY \
  -e ConnectionStrings__Defaut \
  -e NVIDIA_API_KEY -e TRANSCRIPTION_API_KEY \
  -e MEDIAS_ACCESS_KEY -e MEDIAS_SECRET_KEY \
  -e Medias__Endpoint -e Medias__Region -e Medias__Bucket \
  -e Llm__Fournisseur=Nvidia \
  agent24
```

`-e NOM` sans valeur transmet la variable de ton environnement (tes secrets Codespaces) : aucune valeur n'apparaît dans l'historique du shell.
`--memory=512m` reproduit la limite de Render. Les journaux doivent montrer, dans l'ordre : démarrage de wuzapi,
`wuzapi répond (après N s)`, démarrage de l'application, puis `Now listening on: http://0.0.0.0:10000`.
Pour mesurer la mémoire : `docker stats --no-stream`.

> **Un seul wuzapi à la fois par numéro WhatsApp.** N'exécute pas `dotnet run` et le conteneur en même temps avec la même base :
> les deux essaieraient de piloter les mêmes comptes WhatsApp.

## Variables d'environnement

Les noms avec deux soulignés (`Llm__Fournisseur`) remplacent le réglage de `appsettings.json` du même chemin (`Llm:Fournisseur`).
**Obligatoire** = le conteneur ne démarre pas, ou la fonction ne marche pas, sans elle.

### wuzapi

| Nom | Obligatoire | Rôle | Où la trouver |
|---|---|---|---|
| `DB_HOST` | oui | Hôte PostgreSQL de wuzapi | Supabase → **Connect** → *Session pooler* (compatible IPv4) |
| `DB_PORT` | oui | Port | `5432` (mode session) |
| `DB_USER` | oui | Utilisateur | Même écran : `postgres.<référence-du-projet>` |
| `DB_PASSWORD` | oui | Mot de passe de la base | Celui choisi à la création du projet (Supabase → Project Settings → Database, pour le réinitialiser) |
| `DB_NAME` | oui | Nom de la base | `postgres` |
| `DB_SSLMODE` | oui | Mode SSL | `require` |
| `WUZAPI_GLOBAL_ENCRYPTION_KEY` | oui | Clé de chiffrement de wuzapi | À générer : `openssl rand -hex 16` (32 caractères). À conserver : la changer peut rendre illisibles des données chiffrées par wuzapi |
| `WUZAPI_ADMIN_TOKEN` | oui | Jeton admin de wuzapi | À générer : `openssl rand -hex 32`. **Même valeur que pour l'application** |
| `WUZAPI_HMAC_KEY` | oui | Clé de signature des webhooks | À générer : `openssl rand -hex 32` (32 caractères minimum). **Même valeur que pour l'application** ; le script en déduit `WUZAPI_GLOBAL_HMAC_KEY` (ne pas la définir) |

### Application

| Nom | Obligatoire | Rôle | Où la trouver |
|---|---|---|---|
| `ConnectionStrings__Defaut` | oui | Chaîne de connexion PostgreSQL (format Npgsql) : `Host=…;Port=5432;Database=postgres;Username=postgres.<réf>;Password=…;SSL Mode=Require` | Mêmes informations que `DB_*` (Supabase → Connect) |
| `WUZAPI_ADMIN_TOKEN` | oui | Création des utilisateurs wuzapi | Voir ci-dessus (même valeur) |
| `WUZAPI_HMAC_KEY` | oui | Vérification de la signature des webhooks | Voir ci-dessus (même valeur) |
| `Llm__Fournisseur` | non | `Nvidia` ou `Claude` (défaut de `appsettings.json` : `Nvidia`) | — |
| `NVIDIA_API_KEY` | oui si `Nvidia` | Clé d'API du modèle de langage | build.nvidia.com (clé `nvapi-…`) |
| `ANTHROPIC_API_KEY` | oui si `Claude` | Clé d'API Anthropic | console.anthropic.com |
| `TRANSCRIPTION_API_KEY` | oui pour les vocaux | Clé de l'API de transcription (compatible OpenAI, Groq par défaut) | console.groq.com |
| `Medias__Endpoint` | oui pour les médias | Adresse de l'API S3 : `https://<réf>.storage.supabase.co/storage/v1/s3` | Supabase → Storage → *S3 Connection* |
| `Medias__Region` | oui pour les médias | Région de signature S3 | Même écran |
| `Medias__Bucket` | non | Nom du bucket **privé** (défaut : `medias`) | À créer dans Supabase → Storage |
| `Medias__TailleMaxOctets` | non | Taille maximale d'un fichier enregistré (défaut : 4 000 000) | — |
| `MEDIAS_ACCESS_KEY`, `MEDIAS_SECRET_KEY` | oui pour les médias | Identifiants S3 | Supabase → Storage → *S3 Connection* → *New access key* (la clé secrète n'est affichée qu'une fois) |
| `AllowedHosts` | non | Hôtes acceptés (défaut `*`). Si tu le restreins, ajoute `127.0.0.1` : le webhook de wuzapi arrive avec cet hôte | — |

Sans les variables `Medias__*` et `MEDIAS_*`, le site démarre mais les vocaux et images reçus ne sont ni enregistrés ni affichés
(l'erreur est écrite dans les journaux, sans les valeurs).

### Render et image Docker (en général, rien à saisir)

| Nom | Rôle |
|---|---|
| `PORT` | Port de l'application, fourni par Render (10000 par défaut). Jamais `8080` (réservé à wuzapi) |
| `ASPNETCORE_ENVIRONMENT` | `Production` (déjà dans l'image et dans `render.yaml`) |
| `DOTNET_GCHeapHardLimit` | Plafond du tas géré de .NET, en hexadécimal (`C000000` = 192 Mo), pour tenir dans les 512 Mo de Render avec wuzapi |
| `Wuzapi__BaseUrl`, `Wuzapi__WebhookUrl`, `ASPNETCORE_URLS` | Posées par `docker/entrypoint.sh` : ne pas les définir |

`INSCRIPTION_CODE` n'est lue par aucun code de ce dépôt : la définir n'a aucun effet.

### Autres réglages (`appsettings.json`)

Modifiables aussi par variable d'environnement (par exemple `Quota__MessagesGratuits=100`).

- `Quota:MessagesGratuits` : nombre de réponses de l'agent offertes (seules les réponses de l'agent comptent).
- `Escalade:MessageAttente` : texte du message d'attente ; `Escalade:DelaiMinimumSecondes` : délai minimum entre deux messages d'attente dans une conversation (0 = aucun délai).
- `Contact:Email` : adresse d'aide affichée dans l'espace connecté. `FuseauHoraire` : fuseau d'affichage des heures (stockées en UTC).
- `Rafales` : `FenetreSecondes` (silence attendu avant de traiter), `AttenteMaximaleSecondes`, `AppelsLlmSimultanes`.
- `Transcription` : `BaseUrl`, `Modele`, `DureeMaxSecondes` (vocal plus long : non écouté), `DelaiSecondes`.
- `Humain` : `DelaiMinimumSecondes`, `MillisecondesParCaractere`, `DelaiMaximumSecondes` (temps de frappe par bulle), `NombreMaxBulles`.
- `Llm` : `Fournisseur`, `Modele`, `MaxTokens`, `NombreMessagesHistorique`, `NvidiaModele`.

## Vérifications

| Adresse | Réponse attendue | Ce que cela prouve |
|---|---|---|
| `/health` | `200` `{"statut":"ok"}` | L'application répond (utilisée par Render) |
| `/health/db` | `200` `{"statut":"ok","base":"ok"}`, sinon `503` `{"statut":"erreur","base":"indisponible"}` | La base PostgreSQL est joignable (5 secondes au plus). Anonyme, sans aucun détail technique : c'est l'adresse à surveiller avec UptimeRobot |

Les deux sont anonymes. Dans les journaux de Render, le premier démarrage doit montrer l'attente de wuzapi puis l'écoute de l'application ;
aucune valeur secrète ne doit y apparaître.

## Espace connecté

Chaque compte est lié à un commerce ; toutes les données sont filtrées sur ce commerce.

- **Accueil** : étapes de démarrage, chiffres du jour, quota, graphique des 24 dernières heures, activité récente.
- **Conversations** : liste et fil de discussion, recherche, envoi manuel, mode Auto / Humain par conversation.
- **Mon WhatsApp** : connexion par QR code, pause et reprise de l'agent, déconnexion.
- **Paramètres** : nom du commerce et fiche utilisée par l'agent.

### Message d'attente et « À traiter »

Quand l'agent ne peut pas répondre (demande de responsable, information absente de la fiche, agent en pause, quota atteint),
la conversation passe en « À traiter » et le client reçoit un message d'attente. Il n'en reçoit pas un second avant
`Escalade:DelaiMinimumSecondes`. Le commerçant reprend la main, ou laisse l'agent continuer, depuis le fil de discussion.

### Conversation : vocaux, images, lots, rythme humain

- **Lots** : les messages d'une même rafale sont regroupés (`Rafales`) ; l'agent fait un seul appel au LLM et une seule réponse par lot.
- **Vocaux** : transcrits par une API compatible OpenAI (`Transcription`) ; un vocal trop long n'est pas écouté.
- **Images et stickers** : transmis au LLM (4 au maximum par appel) ; dans l'historique, seule la mention est gardée.
- **Fichiers reçus** : rangés dans le bucket privé Supabase Storage (jamais sur le disque). Ils sont à sauvegarder avec la base :
  sans eux, les vocaux et images déjà reçus ne s'affichent plus.
- **Rythme humain** (`Humain`) : messages marqués lus, « en train d'écrire… », réponse en une à trois bulles.
- **Langue** : l'agent répond dans la langue du client ; le message d'attente est bilingue (`Escalade:MessageAttente`).

### Temps réel (SignalR)

Le serveur envoie un petit événement au groupe du commerce (hub `/hubs/conversations`) ; le navigateur recharge alors la partie concernée
(HTML rendu par Razor) : Accueil, Conversations et Mon WhatsApp se mettent à jour sans recharger la page. Le client SignalR
(`wwwroot/lib/signalr/signalr.min.js`) est versionné avec le projet. Render laisse passer les WebSockets.

## Livraison : bon diffusé dans le groupe WhatsApp des livreurs

Cas d'usage : une entreprise de livraison dont les clients écrivent au numéro du commerce pour demander une course. L'agent réunit les informations,
puis **diffuse le bon dans le groupe WhatsApp des livreurs** : le premier livreur qui répond « Je prends » obtient la course.

1. **Groupe des livreurs** : dans *Paramètres*, ajoutez à la fiche du commerce une ligne (aucune migration) :
   `GROUPE | 120363012345678901@g.us` (identifiant du groupe). Le numéro WhatsApp de l'agent doit être membre du groupe.
   Pour trouver l'identifiant : `GET /group/list` de wuzapi (en-tête `token` de la session du commerce) renvoie les groupes avec leur `JID`.
   Les lignes `LIVREUR | ...` restent facultatives : elles servent seulement à ce que l'agent ne réponde pas si un livreur écrit en privé au numéro du commerce.
   Ces lignes (`GROUPE` et `LIVREUR`) sont retirées de la fiche avant l'appel au LLM.
2. **Conversation** : l'agent réunit départ, arrivée et colis (et le téléphone du client si WhatsApp ne l'a pas donné). Facultatifs : nom et téléphone du destinataire,
   heure souhaitée, frais (tarif de base de la fiche). Le client ne choisit plus de livreur.
3. **Diffusion** : le LLM répond par un bloc `[LIVRAISON]` (voir `ConstructeurPrompt`). `TraitementLot` l'envoie dans le groupe (`Livraison.FormaterBonGroupe`,
   **sans aucun contact** : ni client ni destinataire) et confirme au client que sa demande est diffusée. Le bon est gardé en mémoire (`BonsOuverts`).
4. **« Je prends »** : un livreur répond au bon (en le citant) par *Je prends*, ou écrit *Je prends BL-jjMM-XXXX*. `WebhookController.TraiterMessageGroupeAsync` désigne le bon
   (code écrit, sinon message cité, sinon l'unique bon ouvert). La prise se fait sous verrou : **le premier gagne**.
   - le groupe reçoit « ✅ Bon … pris par … » ; le livreur reçoit en **privé** le bon complet avec le contact du client ; le client est prévenu qu'un livreur a pris sa course ;
   - un livreur qui répond après reçoit « ❌ déjà pris » (ou « ⌛ expiré »).
5. **Expiration** : un bon que personne ne prend dans `Livraison:ExpirationMinutes` (30 par défaut, `appsettings.json`) expire. `SurveillanceBons` (toutes les 30 s) prévient le groupe,
   envoie un message d'attente au client et passe la conversation « À traiter » : le commerçant reprend la main.
6. **Garde-fous** : groupe absent ou champ vide → le commerçant prend la main ; un même bon n'est pas rediffusé dans les 10 minutes ; seuls les messages du groupe configuré sont lus,
   et seulement s'ils disent « Je prends » (message court).
7. **Annulation et désistement** :
   - *Le client annule* : le LLM répond par `[ANNULER_LIVRAISON] …` ; le bon est fermé, le groupe reçoit « ❌ Le client a annulé le bon … » et, si un livreur l'avait pris, il est prévenu en privé.
     Sans bon actif connu (déjà expiré, ou application redémarrée), l'agent ne confirme rien : le commerçant prend la main.
   - *Le livreur se désiste* : il écrit « Je me désiste » (dans le groupe en répondant au bon, ou en privé au numéro du commerce). Seul le livreur qui a pris le bon le peut.
     Le bon est rediffusé dans le groupe avec un nouveau délai, le livreur reçoit une confirmation, le client est informé qu'on cherche un autre livreur.
   - Un livreur qui a un bon en cours et écrit en privé au numéro du commerce n'est pas traité comme un client : l'agent ne lui répond pas.
8. **Limite de cette version** : les bons ouverts sont **en mémoire**. Un redémarrage de l'application les fait oublier (le client n'est alors pas prévenu de l'expiration).
   Évolution prévue : une table `BonLivraison` en base.

## Limites de l'offre gratuite (déploiement de test)

- Render endort le service après 15 minutes sans trafic entrant : un service endormi **ne reçoit aucun message WhatsApp**.
- 750 heures gratuites par mois et par espace de travail ; le disque est éphémère ; Render peut redémarrer le service à tout moment.
- Supabase met en pause un projet gratuit peu utilisé pendant une semaine.

Les conséquences et les parades sont détaillées dans [DEPLOIEMENT.md](DEPLOIEMENT.md).
