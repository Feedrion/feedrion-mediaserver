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
