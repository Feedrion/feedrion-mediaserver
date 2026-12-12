# Revue indépendante MediaServer du 12 décembre 2026

Base faa217b59734313783656eabb6b574f3adf12c97. Jellyfin et Emby. Revue des sources et comparaison du contrat HTTP avec le backend. Les propositions restent soumises à validation individuelle. Le rapport est le seul fichier modifié. Aucun audit précédent utilisé. Les contraintes de CLAUDE.md sont conservées, notamment la séparation des comptes, la sélection des bibliothèques, le choix du seuil par le lecteur, Premium, la compatibilité des versions et l’absence de titres dans les charges utiles de lecture.

## Premier lot à valider

Chemins relatifs à src/Feedrion.MediaServer.Core. Pour chaque changement, conserver la lecture des fichiers existants, tester l’arrêt et la reprise avec un profil jetable, ne jamais restaurer une session révoquée lors d’un retour de version.

### MS-01 · P1 · Dissociation annulée localement

SyncEngine.cs L165–227, 441–479, 588–593 et SyncEngine.Movies.cs L232–237. UnlinkAsync retire le lien pendant qu’une réponse d’inventaire revient. L’ancienne instance est sauvegardée de nouveau avec ses jetons par LinkStore.Save L202–212. Reproduit sur les deux flux et vérifié par réouverture du stockage. Le test ne démontre pas qu’un jeton resterait accepté par un serveur après révocation.

Invalider localement le lien avant toute attente réseau. Utiliser une génération par utilisateur, y compris pour LinkSession.SaveTokens et Forget. Séparer création explicite et mise à jour conditionnelle d’un lien courant. Vérifier la génération après chaque attente, avant envoi et sous le verrou du stockage avant écriture. Annuler la passe obsolète. La déconnexion distante peut utiliser un instantané sans droit de réécriture. Dans PollAsync, revérifier l’identité de la demande après délai et après réponse, retirer uniquement la demande concernée. Une ancienne tentative ne doit ni approuver ni effacer la suivante. Vérifier aussi déliaison pendant rotation et réassociation à un autre compte, sans reprise implicite des anciennes files.

### MS-02 · P1 · Changement de périmètre avant envoi

SyncEngine.cs L292–327, 517–557 et SyncEngine.Movies.cs L160–204. Les changements de sélection vident les deltas d’inventaire. Les lectures en attente sont reprises sans nouvelle vérification de leur provenance. Les deux tests envoient effectivement au faux service une lecture de la bibliothèque retirée. Les propriétés LibraryIds de Models.cs L72 et 220 sont ignorées par JSON et les événements construits en direct perdent cette provenance.

Conserver une enveloppe locale avec origine et révision de sélection, séparée du contrat réseau. Revalider avant import et envoi. Si les anciennes entrées sont indéterminées avec sélection restrictive, suspendre ces entrées et réconcilier via l’adaptateur. Ne pas supprimer aveuglément les intentions de retrait. Relancer le test après réouverture, ajouter un témoin pour une bibliothèque conservée et vérifier l’absence de noms et de chemins sur le réseau. Ne pas changer le sens de null (toutes) et de la liste vide (aucune).

### MS-03 · P1 · Perte de changements pendant un inventaire

SyncEngine.cs L570–595 et SyncEngine.Movies.cs L215–238. Une suppression reçue après constitution du lot complet disparaît au Clear final. Le second cycle ne l’envoie pas. L’état distant peut rester obsolète jusqu’au prochain inventaire complet. Prendre un numéro de séquence avant la lecture de la bibliothèque. Acquitter uniquement les mutations couvertes, conserver celles arrivées ensuite et les envoyer après le dernier lot. Protéger aussi LibraryFullAt et MovieLibraryFullAt contre un changement de sélection en cours. Remplacer la génération à la seconde par une valeur unique conforme au schéma API. Vérifier un ajout puis retrait du même élément, un échec en deuxième page et une relance dans la même seconde.

### MS-04 · P2 · Files de retraits sans limite

LinkStore.cs L113–154. Seuls les ajouts déclenchent le plafond. Les tests atteignent 20 001 suppressions. Les recherches Contains et RemoveAll répétées augmentent le coût de chaque événement. Borner le total des mutations distinctes par type, basculer vers un inventaire complet persistant en cas de dépassement, puis rejouer les mutations ultérieures selon MS-03. Tester l’ordre ajout, suppression, ajout et la dernière intention après redémarrage. Pour les lectures L94–110, l’éviction FIFO au-delà de 20 000 entrées est distincte du quota d’inventaire. Documenter cette limite pendant une longue suspension Premium et prévoir une reprise paginée durable pour les intentions non reconstructibles.

### MS-05 · P1 · Résistance du stockage aux interruptions

LinkStore.cs L174–211 et ActivityLog.cs L84–91. Un JSON valide avec identifiant null provoque une NullReferenceException au démarrage malgré le traitement du JSON invalide. Valider identifiant, cohérence du fichier et collections, isoler uniquement le fichier concerné et signaler un diagnostic sans contenu. Les deux écritures suppriment la version précédente avant déplacement. Une interruption entre ces étapes peut laisser le seul .tmp. Factoriser un remplacement atomique sur le même volume avec permissions restrictives, vidage durable, validation puis publication en mémoire. Tester l’interruption avant et après remplacement sur les deux plateformes. Ne pas promouvoir un fichier temporaire après dissociation. Les jetons sont sérialisés localement, contrôler les permissions et exclure les sauvegardes non chiffrées. Si un coffre hôte est disponible, migrer par référence après validation de lecture.

## Tests complets du premier lot

Insérer ces membres dans la classe CoreTests existante de tests/Feedrion.MediaServer.Core.Tests/CoreTests.cs, qui fournit Engine, Ep, les doublures et Dispose. Rejeu sur copie temporaire en Release, neuf échecs cibles sur neuf. Les interceptions s’exécutent après la réponse simulée et avant son traitement. Les tests de plafond préremplissent la file sans chronométrer 20 000 insertions.

```csharp
        private sealed class Hook : DelegatingHandler
        {
            private readonly Func<string, Task> _callback;
            public Hook(HttpMessageHandler inner, Func<string, Task> callback) : base(inner)
                => _callback = callback;

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken ct)
            {
                var response = await base.SendAsync(request, ct);
                await _callback(request.RequestUri!.AbsolutePath);
                return response;
            }
        }

        private SyncEngine Intercept(LinkStore store, Func<string, Task> onResponse)
            => new SyncEngine(_adapter, store, new HttpClient(new Hook(_api, onResponse)),
                () => "https://feedrion.example/api", (_, _) => { });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Scope_change_rechecks_pending(bool movie)
        {
            var (engine, store) = Engine();
            var libraries = new[] { "lib-kids" };
            if (movie)
                engine.RecordMoviePlayedByServer(UserId, new MovieRef { TvdbId = 12, LibraryIds = libraries });
            else
            {
                var episode = Ep(12);
                episode.LibraryIds = libraries;
                engine.RecordPlayedByServer(UserId, episode);
            }
            Assert.Single(store.Get(UserId)!.PendingEvents.Cast<object>()
                .Concat(store.Get(UserId)!.PendingMovieEvents));
            engine.UpdateSettings(UserId, null, new LinkSettings {
                LibraryIds = new System.Collections.Generic.List<string> { "lib-shows" }
            });
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.Null(store.Get(UserId)!.LastError);
            Assert.Empty(_api.EventBatches);
            Assert.Empty(_api.MovieEventBatches);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Inventory_preserves_new_changes(bool movie)
        {
            var (_, store) = Engine();
            SyncEngine engine = null!;
            var fired = false;
            _adapter.Library.Add(new LibraryItem { TvdbSeriesId = 500, TvdbEpisodeId = 17, ItemId = "ep" });
            _adapter.MovieLibrary.Add(new MovieLibraryItem { TvdbId = 17, ItemId = "item" });
            engine = Intercept(store, path => {
                if (!fired && path.EndsWith(movie ? "/movies/library" : "/mediaserver/library"))
                {
                    fired = true;
                    if (movie) _adapter.MovieLibrary.Clear();
                    else _adapter.Library.Clear();
                    if (movie)
                        engine.RecordMovieLibraryChange(Array.Empty<MovieLibraryItem>(), new[] { "item" });
                    else
                        engine.RecordLibraryChange(Array.Empty<LibraryItem>(), new[] { 17 });
                }
                return Task.CompletedTask;
            });
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.True(fired);
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.Null(store.Get(UserId)!.LastError);
            if (movie) Assert.Contains(_api.MovieLibraryBatches, b => b.Removed.Contains("item"));
            else Assert.Contains(_api.LibraryBatches, b => b.Removed.Contains(17));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Unlink_wins_over_pending_sync(bool movie)
        {
            var (_, store) = Engine();
            SyncEngine engine = null!;
            var fired = false;
            engine = Intercept(store, async path => {
                if (path.EndsWith(movie ? "/movies/library" : "/mediaserver/library"))
                {
                    await engine.UnlinkAsync(UserId, CancellationToken.None);
                    fired = store.Get(UserId) == null;
                }
            });
            await engine.RunOnceAsync(CancellationToken.None);
            Assert.True(fired);
            Assert.Null(new LinkStore(_dir).Get(UserId));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Removals_are_bounded(bool movie)
        {
            var state = new LinkState();
            for (var i = 0; i < LinkState.MaxPendingLibrary; ++i)
            {
                if (movie) state.PendingMovieLibraryRemoved.Add(i.ToString());
                else state.PendingLibraryRemoved.Add(i);
            }
            if (movie)
                state.EnqueueMovieLibrary(Array.Empty<MovieLibraryItem>(), new[] { "extra" });
            else
                state.EnqueueLibrary(Array.Empty<LibraryItem>(), new[] { -1 });
            Assert.True(state.PendingMovieLibraryRemoved.Count <= LinkState.MaxPendingLibrary);
            Assert.True(state.PendingLibraryRemoved.Count <= LinkState.MaxPendingLibrary);
        }

        [Fact]
        public void Damaged_entry_does_not_prevent_startup()
        {
            var (_, _) = Engine();
            File.WriteAllText(Path.Combine(_dir, "link-invalid.json"), "{\"server_user_id\":null}");
            Assert.NotNull(new LinkStore(_dir).Get(UserId));
        }
```

## Synchronisation inverse et films

### MS-06 · P1 · Curseur avancé malgré une erreur d’écriture

SyncEngine.cs L618–659 et SyncEngine.Movies.cs L261–297. Si MarkPlayed ou MarkMoviePlayed lève une exception, le moteur journalise l’erreur, sauvegarde le curseur suivant et peut afficher une passe réussie. Reproduit avec IOException. À court terme, ne pas acquitter cette page, propager une erreur de synchronisation et rejouer les écritures idempotentes. À terme, distinguer explicitement une absence locale, un refus de périmètre, un élément déjà vu et une erreur transitoire. Prévoir un journal de reprise durable si l’on veut poursuivre les autres pages. Conserver l’anti-écho avant l’écriture, retirer les réservations de cette tentative en cas d’échec certain. Valider sur une page de trois lectures dont la deuxième échoue, puis redémarrer et vérifier les trois états finaux sans renvoi parasite. Le faux serveur actuel consomme la liste dès la lecture, il faudra simuler la pagination par curseur pour ce test de reprise intégral.

### MS-07 · P2 · Même film, nouvelle clé

Models.cs L189–207 et LinkStore.cs L103–110. Le passage d’IMDb seul à IMDb et TheTVDB modifie la clé primaire et conserve deux intentions opposées. Utiliser les alias de MovieIds.AllKeys pour identifier le même film en file, conserver la dernière intention et les identifiants cohérents. Ne pas fusionner automatiquement deux films dont les identifiants de même type se contredisent. Vérifier la réouverture du stockage et le coût sur 20 000 entrées. Le témoin à deux IMDb distincts passe déjà.

### MS-08 · P3 · Compteur incomplet dans la réponse d’administration

LinkView.cs L19 et 39. Un film seul en attente laisse pendingEvents à zéro. Définir ce champ comme total si le contrat le permet. Sinon conserver sa valeur historique et ajouter pendingMovieEvents et pendingTotal, puis adapter le test. Afficher la ventilation et l’âge du plus ancien élément dans les deux pages d’administration. Montrer quand les films sont suspendus après un 404 sans cacher la réussite des épisodes.

### Tests complémentaires

Ajouter using System.Collections.Generic en tête de CoreTests.cs puis insérer les membres suivants dans la même classe. Les deux tests de curseur, la fusion des alias et le compteur échouent sur la base. Le dernier test passe. L’assertion du compteur exprime l’option du total.

```csharp
        private sealed class FailingAdapter : IMediaServerAdapter, IMovieAdapter
        {
            private readonly FakeAdapter _inner = new FakeAdapter();
            public string Kind => _inner.Kind;
            public ServerInfo DescribeServer() => _inner.DescribeServer();
            public IReadOnlyList<MediaLibrary> ListLibraries() => _inner.ListLibraries();
            public IReadOnlyList<MediaSeries> ListSeries() => _inner.ListSeries();
            public IReadOnlyList<LibraryItem> ListLibraryEpisodes() => _inner.Library;
            public IReadOnlyList<WatchEvent> ListPlayedEpisodes(string user) => _inner.History;
            public IReadOnlyList<MovieLibraryItem> ListLibraryMovies() => _inner.MovieLibrary;
            public IReadOnlyList<MovieWatchEvent> ListPlayedMovies(string user) => _inner.MovieHistory;
            public LibraryItem? Find(int series, int? id, int? season, int? number) => null;
            public LibraryItem? MarkPlayed(string user, RemoteWatch watch,
                Func<IReadOnlyList<string>?, bool> covers) => throw new IOException("test");
            public MovieLibraryItem? MarkMoviePlayed(string user, RemoteMovieWatch watch,
                Func<IReadOnlyList<string>?, bool> covers) => throw new IOException("test");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Reverse_failure_keeps_cursor(bool movie)
        {
            var (_, store) = Engine();
            var state = store.Get(UserId)!;
            state.WatchCursor = state.MovieWatchCursor = "before";
            store.Save(state);
            if (movie) _api.MovieWatches.Add(new RemoteMovieWatch { TvdbId = 12 });
            else _api.Watches.Add(new RemoteWatch { TvdbSeriesId = 500, TvdbEpisodeId = 12 });
            var engine = new SyncEngine(new FailingAdapter(), store, new HttpClient(_api),
                () => "https://feedrion.example/api", (_, _) => { });
            await engine.RunOnceAsync(CancellationToken.None);
            var saved = new LinkStore(_dir).Get(UserId)!;
            Assert.Equal("before", movie ? saved.MovieWatchCursor : saved.WatchCursor);
            Assert.NotNull(saved.LastError);
        }

        [Fact]
        public void Film_metadata_enrichment_keeps_last_intent()
        {
            var state = new LinkState();
            state.EnqueueMovie(new MovieWatchEvent { ImdbId = "tt001", Type = WatchEvent.Watched });
            state.EnqueueMovie(new MovieWatchEvent {
                ImdbId = "tt001", TvdbId = 42, Type = WatchEvent.Unwatched
            });
            Assert.Equal(WatchEvent.Unwatched, Assert.Single(state.PendingMovieEvents).Type);
        }

        [Fact]
        public void Movies_in_queue_are_visible()
        {
            var state = new LinkState();
            state.EnqueueMovie(new MovieWatchEvent { TvdbId = 42, Type = WatchEvent.Watched });
            Assert.Equal(1, LinkView.From(UserId, null, state, null).PendingEvents);
        }

        [Fact]
        public void Different_films_stay_distinct()
        {
            var state = new LinkState();
            state.EnqueueMovie(new MovieWatchEvent { ImdbId = "tt001", Type = WatchEvent.Watched });
            state.EnqueueMovie(new MovieWatchEvent { ImdbId = "tt002", Type = WatchEvent.Watched });
            Assert.Equal(2, state.PendingMovieEvents.Count);
        }
```

## Hôtes, administration et livraison

### MS-09 · P2 · Latence et reprise de l’inventaire local

Jellyfin.Plugin.Feedrion/FeedrionSyncService.cs L67–93 et 169–233, Emby.Plugin.Feedrion/FeedrionEntryPoint.cs L137–166 et 245–309. Les callbacks ajoutent des éléments à quatre dictionnaires sans réveiller la boucle. En période calme elle attend au minimum cinq minutes, quinze par défaut. La condition de 30 secondes après expiration de cette attente ne provoque donc pas de vidage périodique à 30 secondes. Un arrêt avant FlushLibrary perd les mutations en mémoire. Les retraits sont transmis à chaque lien sans le filtrage appliqué aux ajouts dans SyncEngine.cs L268–282 et son équivalent films. Un doublon hors sélection peut retirer une copie toujours disponible.

Créer une file commune aux deux hôtes, indexée par identité locale et dernière mutation, avec signal dès le premier changement et regroupement borné. Préserver la cadence de récupération distante quand rien ne change. Ne retirer un événement de la file qu’après persistance réussie. Enregistrer un besoin de rescan lors d’un arrêt interrompu. Pour les retraits, vérifier l’appartenance connue au lien et chercher une autre copie autorisée avant de supprimer la disponibilité. Sur horloge simulée, ajouter puis retirer au milieu d’un cycle de 15 minutes, vérifier un seul traitement dans la fenêtre choisie et aucune fuite d’ID hors périmètre. Mesurer écritures et appels pour 10 000 ajouts.

### MS-10 · P2 · Sélection de la bonne copie

JellyfinAdapter.cs L230–245, 282–284, 392–433 et EmbyAdapter.cs L227 et 392–434. L’index conserve un seul élément par clé. Avec deux copies d’un même titre, la dernière peut être hors sélection et masquer la copie autorisée. Indexer plusieurs candidats, appliquer covers avant choix et départager de façon stable. Invalider les index lors des modifications de bibliothèque sans attendre l’expiration de dix minutes. Vérifier les deux ordres d’insertion, un déplacement de bibliothèque, une copie supprimée et les alias IMDb/TMDB. Ne pas élargir le périmètre en cas d’erreur de résolution.

### MS-11 · P2 · Écran fermé et requêtes tardives

Configuration/configPage.js côté Emby L58, 221, 235–246, 414 et Configuration/configPage.html côté Jellyfin L328, 342–353, 521. La fermeture annule seulement le timer existant. Une réponse retardée peut le réarmer. Un échec est aussi susceptible de remplacer une liste valide par une liste vide. Mutualiser la logique de rafraîchissement dans une source commune livrée dans chaque plugin. Invalider la génération à la fermeture, ignorer toute ancienne réponse, distinguer échec et résultat vide, préserver la sélection non enregistrée. Tester avec horloge virtuelle et promesse terminée après fermeture, puis réouverture et réponse inversée. Ne pas recréer le timer hors écran. Valider le lien d’appairage en HTTPS sur une origine prévue avant affichage, conserver noopener et noreferrer. Garder les sérialisations propres aux deux serveurs.

### MS-12 · P2 · Vérification de compatibilité Emby

scripts/package.py L50–69. La recherche textuelle de System.Text.Json dépend de l’ordre des attributs XML. En inversant simplement Version et Include, la version 10 du projet fictif n’est plus refusée. Le projet livré ici référence bien 8.0.6. Lire le XML, refuser une référence absente ou non résolue, contrôler aussi le graphe réellement résolu et la référence de la DLL livrée. Extraire de même l’ABI Jellyfin et vérifier Controller et Model. Garder le MD5 de compatibilité du catalogue avec les SHA-256 et la signature de publication. Tester le chargement effectif sur Emby .NET 8 avant diffusion.

Fichier proposé tests/test_package.py à lancer depuis la racine avec python -m unittest discover -s tests -p test_package.py. Un sous-cas échoue sur quatre, les trois témoins passent.

```python
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from scripts.package import _check_emby_references


class EmbyReferences(unittest.TestCase):
    def test_reference_order(self):
        for major, accepted in [(8, True), (10, False)]:
            for reverse in [False, True]:
                with self.subTest(major=major, reverse=reverse), TemporaryDirectory() as d:
                    project = Path(d) / "Test.csproj"
                    attrs = ['Include="System.Text.Json"', f'Version="{major}.0.0"']
                    if reverse:
                        attrs.reverse()
                    project.write_text('<Project><ItemGroup><PackageReference '
                                       + ' '.join(attrs) + ' /></ItemGroup></Project>')
                    if accepted:
                        _check_emby_references(project)
                    else:
                        with self.assertRaises(SystemExit):
                            _check_emby_references(project)


if __name__ == "__main__":
    unittest.main()
```

## Complément MS-01 · Annulation pendant l’appairage

Ce cas distinct réutilise Hook et Intercept du premier bloc. Insérer dans CoreTests. Une annulation locale effectuée pendant le retour de pair/poll laisse réapparaître le lien en mémoire. L’assertion mémoire échoue, l’assertion disque suivante n’est donc pas atteinte dans ce test. Les deux cas d’inventaire du premier bloc vérifient séparément le stockage après redémarrage. Après correction, préférer attendre la tâche de fin de tentative exposée au test au lieu d’un délai borné. Aucun serveur réel contacté.

```csharp
        [Fact]
        public async Task Cancelled_pairing_cannot_recreate_link()
        {
            var (_, store) = Engine(linked: false);
            var intercepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SyncEngine engine = null!;
            engine = Intercept(store, async path => {
                if (!path.EndsWith("/pair/poll")) return;
                await engine.UnlinkAsync(UserId, CancellationToken.None);
                intercepted.TrySetResult(true);
            });
            _api.PairStatus = "approved";
            await engine.StartLinkAsync(UserId, null, null, CancellationToken.None);
            await intercepted.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await engine.WaitForWorkAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
            Assert.Null(store.Get(UserId));
            Assert.Null(new LinkStore(_dir).Get(UserId));
        }
```

## Relevé des 41 fichiers de la base

### Moteur commun dans src/Feedrion.MediaServer.Core

| Fichier | Point contrôlé et action proposée |
|---|---|
| ActivityLog.cs | MS-05. Conserver 50 entrées locales, prévoir effacement par liaison et expliquer aux administrateurs que les noms sont conservés localement. |
| Feedrion.MediaServer.Core.csproj | netstandard2.0 et System.Text.Json 8.0.6. Compiler également chaque hôte, le moteur est inclus par les sources. |
| FeedrionClient.cs | L61–79, 149–240. Le verrou de rotation est par instance alors que ClientFor recrée le client. Sérialiser par liaison, comparer la génération avant rotation et sauvegarde. Rejeter une réponse vide pour un type attendu et vérifier les accusés de réception avant retrait de file. Réserver les réponses sans corps aux opérations définies ainsi. Exploiter Retry-After sur 429 avec attente bornée et annulable. |
| LinkStore.cs | MS-01, MS-04, MS-05. Éviter la sérialisation complète de listes mutables pendant leur modification. Tester échec disque et rotation simultanée. |
| LinkView.cs | MS-08. Garder la projection sans jetons et remplacer les messages techniques bruts par des codes publics stables. |
| Models.cs | MS-02 et MS-07. Conserver JsonIgnore sur les titres et chemins. Valider les deux jetons non vides et le type de plugin avant acceptation. Les métadonnées déclarées du serveur sont envoyées séparément des événements de lecture. |
| Scrobble.cs | Conserver le seuil de secours 90 hors intervalle 50–100 et la priorité à la fin de lecture signalée par le serveur. Ajouter les bornes exactes 50, 100 et le cas durée inconnue avec lecture terminée. |
| SyncEngine.cs | MS-01 à MS-06. Éviter le verrou global pendant les écritures longues, instrumenter taille de file et durée par étape. Borner la quantité traitée par passe pour que le dernier compte ne soit pas privé de service. |
| SyncEngine.Movies.cs | MS-02 à MS-04, MS-06 et MS-07. Factoriser l’acquittement et le suivi de génération avec les épisodes. Conserver la suspension spécifique de 24 h en cas de 404 films, sans bloquer les épisodes. |

### Plugins sous src

| Répertoire | Fichier | Contrôle ou suite proposée |
|---|---|---|
| Emby.Plugin.Feedrion | Configuration/configPage.html | Préserver les cinq onglets et le chargement du script embarqué. Vérifier navigation clavier et libellés associés. |
| Emby.Plugin.Feedrion | Configuration/configPage.js | MS-11. Conserver le DTO avec AllLibraries et IDs séparés par des virgules. Tester une sélection vide. |
| Emby.Plugin.Feedrion | Emby.Plugin.Feedrion.csproj | MS-12. Contrôler le chargement des références fournies par Emby. Vérifier le besoin de suppression NU1701 à chaque changement de SDK. |
| Emby.Plugin.Feedrion | EmbyAdapter.cs | MS-10. Tester les IDs internes et l’appartenance à plusieurs bibliothèques sur l’hôte. |
| Emby.Plugin.Feedrion | FeedrionApi.cs | Contrôle Admin L75. L165–168 aligner la résolution de l’utilisateur avec la création, conserver une voie de purge pour un utilisateur supprimé. Tester un rôle sans élévation et les délais de synchronisation manuelle. |
| Emby.Plugin.Feedrion | FeedrionEntryPoint.cs | MS-09. L119–135 conserver la tâche de boucle, coordonner annulation et libération du client. Vérifier deux démarrages puis arrêt sans double abonnement. |
| Emby.Plugin.Feedrion | Plugin.cs | Garder les noms des deux ressources embarquées et l’ID stable entre versions. |
| Emby.Plugin.Feedrion | PluginConfiguration.cs | Vérifier les bornes de fréquence et l’URL publique avant sauvegarde, sans toucher aux options par utilisateur. |
| Jellyfin.Plugin.Feedrion | Configuration/configPage.html | MS-11. Tester le corps JSON avec libraryIds null et tableau vide, garder le comportement commun avec Emby. |
| Jellyfin.Plugin.Feedrion | FeedrionController.cs | RequiresElevation L21 et délai lié à la requête sur Sync. Tester révocation pendant l’attente et restauration du bouton après expiration. |
| Jellyfin.Plugin.Feedrion | FeedrionSyncService.cs | MS-09. Contrôler le désabonnement des quatre événements et le dernier lot lors de StopAsync. |
| Jellyfin.Plugin.Feedrion | Jellyfin.Plugin.Feedrion.csproj | Controller et Model 12.3.0, net10.0. Valider le manifeste face aux deux versions avant publication. |
| Jellyfin.Plugin.Feedrion | JellyfinAdapter.cs | MS-10. Vérifier un déplacement d’épisode avant expiration du cache de dix minutes et les GUID au format attendu. |
| Jellyfin.Plugin.Feedrion | Plugin.cs | Conserver l’ID spécifique à Jellyfin et vérifier l’ouverture de la page intégrée depuis le tableau de bord. |
| Jellyfin.Plugin.Feedrion | PluginConfiguration.cs | Même matrice de réglages qu’Emby. Bloquer les bases non HTTPS et confirmer le changement d’origine avant de réutiliser une session, idéalement imposer un nouvel appairage. |
| Jellyfin.Plugin.Feedrion | ServiceRegistrator.cs | Le moteur singleton reçoit un HttpClient construit dans la fabrique. Clarifier la responsabilité de libération, lier les tâches d’appairage à l’arrêt de l’hôte et garder le délai borné. |

### Distribution, documentation et validation

- .github/dependabot.yml, .github/workflows/ci.yml, .github/workflows/release.yml. YAML lu. Les dépendances hôtes ignorées par Dependabot nécessitent une veille manuelle des correctifs compatibles. Épingler les actions à des SHA vérifiés et séparer les droits de publication et de signature des étapes de construction. Maintenir les exécuteurs hébergés pour les contributions publiques.
- .gitignore. Ajouter les caches Python issus des tests de packaging. Directory.Build.props et Feedrion.MediaServer.slnx. XML validé, quatre projets compilés, conserver le traitement des avertissements en erreurs. LICENSE et CLAUDE.md. Conserver la licence et les invariants de confidentialité dans les contributions des deux hôtes.
- README.md et docs/PUBLISHING.md. Documenter les limites des files, le contenu local du journal, la fréquence réelle des inventaires et la vérification de la signature. Ajouter à la recette une installation, une mise à niveau et une désinstallation pour chaque hôte.
- assets/thumb.png décodée et scripts/render_thumb.py analysé syntaxiquement. Conserver les références de police et tester un rendu reproductible. scripts/package.py analysé puis exécuté sur les deux publications, voir MS-12.
- tests/Feedrion.MediaServer.Core.Tests/CoreTests.cs, FakeFeedrion.cs et Feedrion.MediaServer.Core.Tests.csproj. Conserver les fixtures locales, ajouter les cas ci-dessus, remplacer la consommation immédiate des pages simulées par une réponse déterminée par le curseur. Exécuter aussi des tests spécifiques aux deux adaptateurs, absents de ce projet de tests du moteur.

## Contrat et résultats reproductibles

Le contrat HTTP prévoit 500 événements, 5 000 ajouts et 5 000 retraits par lot, une génération de 1 à 32 caractères et jusqu’à 1 000 lectures par page. Les tailles actuelles du moteur sont compatibles. Pour MS-03, un GUID au format N tient sur 32 caractères. Distinguer une acceptation dans la file du service d’une application finale. Conserver les modes Premium suspendu, NeverUnwatch et la compatibilité ascendante avec champs inconnus.

Sur copie isolée avec .NET SDK 10.0.405, restauration en série, compilation Release de la solution sans erreur ni avertissement, 35 tests existants réussis, aucune omission. Le lanceur signale un repli vers son dossier temporaire pour les artefacts VSTest. Publication locale des deux plugins puis scripts/package.py avec version d’essai 0.0.0. Chaque ZIP contient une seule DLL et passe le contrôle CRC. Les quatre empreintes SHA-256 concordent. Les deux scripts d’administration passent node --check après extraction du script Jellyfin. Aucun artefact publié.

Les 15 nouveaux cas xUnit exécutés dans la copie donnent 14 échecs cibles et un témoin réussi. Le test Python de packaging donne un sous-cas en échec sur quatre. Les échecs concernent les assertions nouvelles. Les contrôles statiques, les doublures et la compilation ne vérifient pas le fonctionnement de bout en bout sur un serveur installé. Pas de mesure de charge réelle, de validation visuelle ni de test de signature en production.

## Fonctionnalités envisageables après correction

Ajouter une simulation locale de la sélection avant application avec les seuls compteurs d’éléments inclus, exclus et indéterminés. Afficher la progression distincte des films et des épisodes, le motif de suspension et la prochaine reprise. Proposer une réconciliation manuelle limitée à une liaison et une bibliothèque, avec confirmation explicite pour les changements de périmètre, sans transmettre les titres ni les chemins.

## Complément du 12 décembre 2026 · Pannes et charge locale

### MS-13 · P1 · Acquittement HTTP incomplet

FeedrionClient.cs L149–175 accepte un corps vide et désérialise un objet sans compteurs avec les valeurs par défaut. SyncEngine.cs L557–565 et SyncEngine.Movies.cs L204–210 ignorent le résultat et retirent les événements. Six essais sur copie jetable, films puis épisodes selon la variante. Une file contenant un élément avant la passe en contient zéro après relecture du disque dans chacun des cas. Ces résultats simulent une réponse non conforme, ils ne prouvent pas que le service la produit normalement.

Le contrat prévoit accepted et ignored. Le service actuel compte chaque ligne comme acceptée ou ignorée. Valider que les deux entiers sont présents, positifs ou nuls et que leur somme en arithmétique large vaut la taille du lot. Acquitter aussi les refus fonctionnels explicitement comptés, sans les confondre avec des lectures effectivement enregistrées. Mettre un résultat ambigu en attente de rapprochement, arrêter la boucle et signaler un motif local. Éviter la répétition immédiate car le serveur peut déjà avoir accepté le lot. Étudier une clé d’idempotence persistante et additive avant toute relance automatique. Conserver les protections Premium et 404. Dans FakeFeedrion.cs, remplacer le succès constant de une ligne par la taille effective du lot pour les tests à plusieurs événements. Tester le corps conforme avec un accepté et un ignoré ainsi que le cas de deux zéros pour un lot non vide.

Ajouter ces membres dans CoreTests.cs avec les auxiliaires existants. Six assertions de persistance en échec, les assertions LastError suivantes sont donc à rejouer après modification.

```csharp
        private sealed class Reply : DelegatingHandler
        {
            private readonly string _body;
            public Reply(HttpMessageHandler inner, string body) : base(inner) => _body = body;
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken ct)
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/events"))
                    return await base.SendAsync(request, ct);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
                    Content = new StringContent(_body, System.Text.Encoding.UTF8, "application/json")
                };
            }
        }

        [Theory]
        [InlineData(false, "")]
        [InlineData(true, "")]
        [InlineData(false, "{}")]
        [InlineData(true, "{}")]
        [InlineData(false, "{\"accepted\":0,\"ignored\":0}")]
        [InlineData(true, "{\"accepted\":0,\"ignored\":0}")]
        public async Task Incomplete_ack_keeps_queue(bool movie, string body)
        {
            var (_, store) = Engine();
            var engine = new SyncEngine(_adapter, store, new HttpClient(new Reply(_api, body)),
                () => "https://feedrion.example/api", (_, _) => { });
            if (movie) engine.RecordMoviePlayedByServer(UserId, new MovieRef { TvdbId = 17 });
            else engine.RecordPlayedByServer(UserId, Ep(17));
            var original = new LinkStore(_dir).Get(UserId)!;
            Assert.Equal(1, original.PendingEvents.Count + original.PendingMovieEvents.Count);
            await engine.RunOnceAsync(CancellationToken.None);
            var saved = new LinkStore(_dir).Get(UserId)!;
            Assert.Equal(1, saved.PendingEvents.Count + saved.PendingMovieEvents.Count);
            Assert.NotNull(saved.LastError);
        }
```

### MS-14 · P2 · Coût de la constitution de l’historique

LinkStore.cs L94–110 et Models.cs L80–85. Chaque insertion parcourt la liste déjà remplie et reconstruit les clés des épisodes. Sur des identifiants distincts, le coût des comparaisons croît comme le carré de la taille. La phase d’import L517–530 de SyncEngine.cs fait ce travail sous verrou. Sur le même poste, .NET 10 Release, un passage par taille sans disque ni réseau, en série.

| Épisodes | Durée en ms | Octets alloués cumulés sur le fil |
|---:|---:|---:|
| 100 | 1 | 188 808 |
| 1 000 | 69 | 24 136 440 |
| 5 000 | 594 | 754 996 960 |
| 10 000 | 1 716 | 3 108 568 064 |
| 20 001 | 5 330 | 13 017 180 968 |
| 20 001 avec prototype indexé | 15 | 7 151 136 |

Le volume cumulé inclut les objets déjà libérés. Il ne représente ni la mémoire résidente ni un pic. Les temps proviennent d’un seul passage par taille, avec échauffement différent. Ils motivent une campagne répétée. L’essai du prototype inclut la conversion finale du résultat en tableau. Aucun changement de production. Pour intégrer après accord, indexer la fusion de l’historique et des événements récents par liaison, en conservant la liste JSON et la dernière référence pour les acquittements. Ne pas reconstruire tout l’index à chaque événement. Préserver les événements apparus pendant une requête. Vérifier la réouverture et les écritures concurrentes avant généralisation aux alias films de MS-07.

### Mesure et prototype reproductibles

Ajouter dans CoreTests.cs. Les deux tests passent séparément. La variable facultative FEEDRION_BENCH_FILE désigne un fichier temporaire de mesures. Le premier vérifie le plafond et le dernier état. Le second compare l’ordre des objets à l’implémentation actuelle sur 1 500 mutations déterministes, puis vérifie l’éviction et les bornes sur 20 001 événements. Le prototype est un auxiliaire de test. Il ne couvre ni les écritures sur disque ni les collisions entre clés de nature différente.

```csharp
        [Fact]
        public void Queue_load_preserves_latest_and_respects_bound()
        {
            foreach (var size in new[] { 100, 1000, 5000, 10000, 20001 })
            {
                var state = new LinkState();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 1; i <= size; i++)
                    state.Enqueue(new WatchEvent { TvdbSeriesId = 1, TvdbEpisodeId = i });
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                clock.Stop();
                var track = Environment.GetEnvironmentVariable("FEEDRION_BENCH_FILE");
                if (!string.IsNullOrEmpty(track))
                    File.AppendAllText(track, $"{size} {clock.ElapsedMilliseconds} {allocated}\n");
                Assert.Equal(Math.Min(size, LinkState.MaxPendingEvents), state.PendingEvents.Count);
                Assert.Equal(size, state.PendingEvents.Last().TvdbEpisodeId);
                state.Enqueue(new WatchEvent {
                    TvdbSeriesId = 1, TvdbEpisodeId = size, Type = WatchEvent.Unwatched
                });
                Assert.Equal(WatchEvent.Unwatched, state.PendingEvents.Last().Type);
                Assert.Single(state.PendingEvents, e => e.TvdbEpisodeId == size);
            }
        }

        private static WatchEvent[] Indexed(System.Collections.Generic.IEnumerable<WatchEvent> items)
        {
            var queue = new System.Collections.Generic.LinkedList<WatchEvent>();
            var nodes = new System.Collections.Generic.Dictionary<string,
                System.Collections.Generic.LinkedListNode<WatchEvent>>(StringComparer.Ordinal);
            foreach (var e in items)
            {
                var key = e.EpisodeKey;
                if (nodes.TryGetValue(key, out var previous)) queue.Remove(previous);
                nodes[key] = queue.AddLast(e);
                if (queue.Count <= LinkState.MaxPendingEvents) continue;
                nodes.Remove(queue.First!.Value.EpisodeKey);
                queue.RemoveFirst();
            }
            return queue.ToArray();
        }

        [Fact]
        public void Indexed_queue_matches_reference()
        {
            var random = new Random(42);
            var events = Enumerable.Range(1, 1500).Select(i => new WatchEvent {
                TvdbSeriesId = i % 3 + 1, TvdbEpisodeId = i % 5 == 0 ? null : random.Next(1, 400),
                Episode = i % 20, Season = 1,
                Type = i % 2 == 0 ? WatchEvent.Watched : WatchEvent.Unwatched
            }).ToArray();
            var state = new LinkState();
            foreach (var e in events) state.Enqueue(e);
            Assert.Equal(state.PendingEvents.ToArray(), Indexed(events));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var result = Indexed(Enumerable.Range(1, 20001)
                .Select(i => new WatchEvent { TvdbSeriesId = 1, TvdbEpisodeId = i }));
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            watch.Stop();
            var track = Environment.GetEnvironmentVariable("FEEDRION_BENCH_FILE");
            if (!string.IsNullOrEmpty(track))
                File.AppendAllText(track, $"indexed {watch.ElapsedMilliseconds} {bytes}\n");
            Assert.Equal(20000, result.Length);
            Assert.Equal(2, result.First().TvdbEpisodeId);
            Assert.Equal(20001, result.Last().TvdbEpisodeId);
        }
```

### Dépendances et duplication

OSV consulté sur les versions publiques NuGet issues des quatre project.assets.json de la construction, 19 références Jellyfin, 12 Emby, 10 moteur et 12 tests, avec recouvrement. Aucun avis retourné sur ces références. Les versions réellement fournies par les serveurs et les outils Python de rendu restent à contrôler séparément. Pour les sources C#, la comparaison des corps de méthodes reconnus sur une seule ligne de signature avec accolade à la ligne suivante a relevé six groupes identiques d’au moins dix lignes après retrait des espaces en tête et des commentaires isolés. Cette recherche ne couvre pas toutes les formes de C#.

Commencer par mutualiser Lookup et LookupMovie (JellyfinAdapter.cs L258 et 409, EmbyAdapter.cs L256 et 410), la construction d’index et la sélection des candidats de MS-10. Garder la récupération et les conversions d’objets dans les adaptateurs de chaque hôte. Les deux ListLibraryMovies L350–366 se prêtent ensuite à une fonction commune d’indexation. Ne pas fusionner directement les accès SDK derrière Compute malgré leur ressemblance. Vérifier l’équivalence sur les deux hôtes, en particulier les identifiants de bibliothèque et la disparition d’un média.

Le rapport comporte désormais 14 fiches. Ces huit essais xUnit complémentaires produisent six échecs cibles et deux succès. Les 35 tests initiaux, le premier lot de régressions et le contrôle de packaging restent comptés séparément.
