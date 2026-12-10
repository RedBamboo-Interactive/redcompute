using System.Text.RegularExpressions;
using RedCompute.Plugin.VoicePipeline.Text;
using Xunit;

namespace RedCompute.App.Tests.VoicePipeline;

/// <summary>The ghost filter ported from the nova_voix base: the same cases as its tests (tests/test_oreille_octets.py).</summary>
public sealed class GhostFilterTests
{
    private static readonly string Douze = "sous-titres " + string.Join(" ", Enumerable.Repeat("mot", 11)); // 12 words with a ghost: removed
    private static readonly string Treize = Douze + " encore";                                              // 13 words: kept

    public static IEnumerable<object[]> Cases()
    {
        yield return Case([], "", 0);
        yield return Case([("Bonjour", 0.1)], "Bonjour", 0);
        yield return Case([(" Bonjour ", 0.1), ("Sous-titrage ST' 501", 0.1), ("la suite", 0.2)], "Bonjour la suite", 1);
        yield return Case([("bruit", 0.6), ("presque", 0.59)], "presque", 1);
        yield return Case([(null, 0.1), ("", 0.9), ("   ", 0.1), ("reste", 0)], "reste", 0);
        yield return Case([(Douze, 0.1)], "", 1);
        yield return Case([(Treize, 0.1)], Treize, 0);
        yield return Case([("Merci d'avoir regardé cette vidéo", 0.0), ("ABONNEZ-VOUS", 0.0), ("amara.org", 0.0)], "", 3);
        yield return Case([("Active les sous-titres stp", 0.1), ("et lance la vidéo", 0.1)], "et lance la vidéo", 1);
        yield return Case([("N'oubliez pas de vous abonner", 0.3), ("oui", 0.7)], "", 2);
    }

    private static object[] Case((string? Text, double Prob)[] segments, string expectedText, int expectedRemoved)
        => [segments, expectedText, expectedRemoved];

    [Theory]
    [MemberData(nameof(Cases))]
    public void Matches_the_nova_voix_cases((string? Text, double Prob)[] segments, string expectedText, int expectedRemoved)
    {
        var (text, removed) = GhostFilter.Filter(segments);
        Assert.Equal(expectedText, text);
        Assert.Equal(expectedRemoved, removed);
    }

    [Fact]
    public void A_lazy_sequence_is_enough()
    {
        static IEnumerable<(string?, double)> Gen() { yield return ("a", 0); yield return ("b", 0); }
        Assert.Equal(("a b", 0), GhostFilter.Filter(Gen()));
    }
}

public sealed class OralizerTests
{
    // Realistic replies of Nova in the chat: Markdown, code, tables, lists, emojis, versions, times, URLs.
    public static readonly string[] Corpus =
    [
        "J'ai mis à jour le plugin en **v0.3** : la build passe et les 42 tests sont verts. Tu peux relancer RedCompute quand tu veux.",
        "Voici ce que j'ai trouvé :\n\n1. Le fichier `config.json` est lu au démarrage.\n2. La clé `sttProvider` doit être nommée exactement.\n3. Sans elle, la session échoue.\n\nDis-moi si tu veux que je corrige.",
        "Le résultat :\n\n```csharp\nvar x = new Foo();\nConsole.WriteLine(x);\n```\n\nCe code crée l'objet puis l'affiche.",
        "| Étape | Durée |\n|---|---|\n| STT | 0,4 s |\n| TTS | 1,2 s |\n\nLe TTS est donc le poste le plus long.",
        "Rendez-vous à 13 h 30 pour la revue. La note et le dépôt sont dans le chat. https://example.org/docs/note-v0.6.md?x=1&y=2",
        "C'est prêt ✅ 🎉 Merci d'avoir attendu ! Le correctif est dans `VoicePipelineProvider.cs` (voir [la PR](https://example.org/pr/12)).",
        "# Bilan\n\n- Chromium : OK\n- Firefox : reporté\n- Téléphone : plus tard\n\n> À retenir : loopback strict.",
        "Il faut installer M. Dupont, Dr Martin, etc. Ensuite, on teste la version 3.2. Puis on livre.",
        "Je n'ai pas pu lancer `dotnet test --filter \"FullyQualifiedName~VoicePipeline\" --artifacts-path /tmp/x/y/z` : le chemin n'existe pas.",
        "Une réponse très longue qui continue encore et encore, avec beaucoup de mots, de virgules, et de propositions, afin de dépasser la longueur maximale d'une phrase pour vérifier que la coupe se fait à une virgule ou à un espace plutôt qu'au milieu d'un mot, ce qui serait désagréable à entendre.",
        "Oui.",
    ];

    // Replies with negations: a word dropped from them changes the meaning, which a set of words can not see.
    public static readonly string[] Negations =
    [
        "Ce n'est pas terminé, mais je n'ai pas bloqué le déploiement. Ne lance jamais ça en production.",
        "Non, ce n'est pas possible sans l'accès.",
    ];

    /// <summary>Exact expected readings (reviewed by hand): any change of the oralizer shows here.</summary>
    public static IEnumerable<object[]> Golden()
    {
        yield return G(0, "J'ai mis à jour le plugin en v0.3 : la build passe et les 42 tests sont verts.", "Tu peux relancer RedCompute quand tu veux.");
        yield return G(1, "Voici ce que j'ai trouvé.", "Le fichier config.json est lu au démarrage.", "La clé sttProvider doit être nommée exactement.", "Sans elle, la session échoue.", "Dis-moi si tu veux que je corrige.");
        yield return G(2, "Le résultat. Ce code crée l'objet puis l'affiche.");
        yield return G(3, "Le TTS est donc le poste le plus long.");
        yield return G(4, "Rendez-vous à 13 h 30 pour la revue.", "La note et le dépôt sont dans le chat.");
        yield return G(5, "C'est prêt Merci d'avoir attendu !", "Le correctif est dans VoicePipelineProvider.cs (voir la PR).");
        yield return G(6, "Bilan. Chromium : OK. Firefox : reporté.", "Téléphone : plus tard. À retenir : loopback strict.");
        yield return G(7, "Il faut installer M. Dupont, Dr Martin, etc.", "Ensuite, on teste la version 3.2. Puis on livre.");
        yield return G(8, "Je n'ai pas pu lancer : le chemin n'existe pas.");
        yield return G(9, "Une réponse très longue qui continue encore et encore, avec beaucoup de mots, de virgules, et de propositions,",
            "afin de dépasser la longueur maximale d'une phrase pour vérifier que la coupe se fait à une virgule ou à un espace plutôt qu'au milieu d'un mot, ce qui serait désagréable à entendre.");
        yield return G(10, "Oui.");
        yield return [Negations[0], new[] { "Ce n'est pas terminé, mais je n'ai pas bloqué le déploiement.", "Ne lance jamais ça en production." }];
        yield return [Negations[1], new[] { "Non, ce n'est pas possible sans l'accès." }];
    }

    [Fact]
    public void Dune_call_answer_omits_source_citations_and_keeps_cinema_and_showtime_prose()
    {
        const string answer = """
            You can see *Dune: Part Three* in Zürich on **Wednesday, December 16**. Blue Cinema Abaton has an **English-language preview at 7 p.m.**, with German and French subtitles. [Blue Cinema showtimes](https://www.bluecinema.ch/de/movies/3149931?cinemas=8b8e41ef-4836-4d0c-90ce-72a7a4cfdb09,cc9b2e82-3ec8-4681-a06b-a8fc9f1d0b9d,afa91289-6085-432a-9fbe-4b40d3f12d04,565d43d4-136b-473b-bed8-68237088c5fb)

            The regular release starts **Thursday, December 17**, including at Arena Sihlcity. [Arena Sihlcity listing](https://www.arena.ch/de/sihlcity/programm/tickets-kaufen/detail?fid=1020572)
            """;
        Assert.Equal([
            "You can see Dune: Part Three in Zürich on Wednesday, December 16.",
            "Blue Cinema Abaton has an English-language preview at 7 p.m., with German and French subtitles.",
            "The regular release starts Thursday, December 17, including at Arena Sihlcity.",
        ], Oralizer.Oralize(answer));
    }

    [Theory]
    [InlineData("[Blue Cinema](https://example.org) lists the preview.")]
    [InlineData("[Blue Cinema](https://example.org) lists the preview.\n\nSources: [The listing](https://example.org)")]
    [InlineData("[Blue Cinema](https://example.org) lists the preview. [Listing](https://example.org) · [Cinema](https://example.org)")]
    public void A_prose_link_keeps_its_words_while_separate_sources_are_omitted(string markdown)
        => Assert.Equal(["Blue Cinema lists the preview."], Oralizer.Oralize(markdown));

    [Fact]
    public void Dune_call_omits_four_sources_when_the_last_sentence_ends_in_bold()
    {
        const string answer = """
            The earliest public screening I found in Zürich is **Tuesday, December 15 at 7:00 p.m.**, at **blue Cinema Abaton’s First Lounge**. It’s in English with German and French subtitles. [7:00 p.m. preview tickets](https://www.bluecinema.ch/de/screening/3335175/seating)

            There’s also an **IMAX preview at 7:30 p.m.** that same night at Abaton, with the same audio and subtitles. [7:30 p.m. IMAX tickets](https://www.bluecinema.ch/de/screening/3320578/seating)

            Both previews are **two days before Zürich’s regular release on Thursday, December 17**. On opening day, Abaton lists English-language IMAX screenings at **5:00 and 8:30 p.m.** [Swiss release dates](https://procinema.ch/de/statistics/filmdb/1020572.html) · [Zürich showtimes](https://outnow.ch/Movies/2026/Dune-PartThree/Kinoprogramm/Zuerich/)
            """;
        Assert.Equal([
            "The earliest public screening I found in Zürich is Tuesday, December 15 at 7:00 p.m., at blue Cinema Abaton’s First Lounge.",
            "It’s in English with German and French subtitles.",
            "There’s also an IMAX preview at 7:30 p.m. that same night at Abaton, with the same audio and subtitles.",
            "Both previews are two days before Zürich’s regular release on Thursday, December 17.",
            "On opening day, Abaton lists English-language IMAX screenings at 5:00 and 8:30 p.m.",
        ], Oralizer.Oralize(answer));
    }

    [Theory]
    [InlineData("The preview starts at **7 p.m.** [Listings](https://example.org).", "The preview starts at 7 p.m.")]
    [InlineData("The preview starts at *7 p.m.* [Listings](https://example.org) · [Tickets](https://example.org).", "The preview starts at 7 p.m.")]
    [InlineData("The venue is **called** [Blue Cinema](https://example.org).", "The venue is called Blue Cinema.")]
    public void Citations_after_formatted_prose_are_dropped_and_prose_anchors_are_preserved(string markdown, string expected)
        => Assert.Equal([expected], Oralizer.Oralize(markdown));

    private static object[] G(int corpusIndex, params string[] expected) => [Corpus[corpusIndex], expected];

    [Theory]
    [MemberData(nameof(Golden))]
    public void The_reading_of_each_reply_is_exactly_the_reviewed_one(string reply, string[] expected)
        => Assert.Equal(expected, Oralizer.Oralize(reply));

    [Fact]
    public void Every_word_said_is_an_ordered_subsequence_of_the_words_received_counting_occurrences()
    {
        foreach (var reply in Corpus.Concat(Negations))
        {
            var spoken = string.Join(" ", Oralizer.Oralize(reply));
            var received = Words(reply).ToList();
            int at = 0;
            foreach (var word in Words(spoken))
            {
                int found = received.FindIndex(at, w => w == word);
                Assert.True(found >= 0, $"{word} is not an ordered word of the reply. Reply: {reply} Spoken: {spoken}");
                at = found + 1;
            }
        }
    }

    private static IEnumerable<string> Words(string text)
        => Regex.Matches(text, @"[\p{L}\p{N}]+").Select(match => match.Value.ToLowerInvariant());

    [Fact]
    public void A_negation_is_kept_in_every_reply_that_has_one()
    {
        foreach (var reply in Corpus.Concat(Negations).Where(r => Words(r).Contains("pas")))
        {
            var said = string.Join(" ", Oralizer.Oralize(reply));
            Assert.Equal(Words(reply).Count(w => w == "pas"), Words(said).Count(w => w == "pas"));
        }
    }

    [Fact]
    public void Code_tables_and_source_urls_are_omitted()
    {
        var spoken = string.Join(" ", Oralizer.Oralize(Corpus[2]));
        Assert.DoesNotContain("Console", spoken);
        Assert.DoesNotContain("```", spoken);

        spoken = string.Join(" ", Oralizer.Oralize(Corpus[3]));
        Assert.DoesNotContain("|", spoken);

        spoken = string.Join(" ", Oralizer.Oralize(Corpus[4]));
        Assert.DoesNotContain("http", spoken);
        Assert.DoesNotContain("example.org", spoken);
        Assert.DoesNotContain("un lien", spoken);
    }

    [Fact]
    public void Emojis_and_markup_are_removed_and_inline_code_is_kept_as_a_word()
    {
        var spoken = string.Join(" ", Oralizer.Oralize(Corpus[5]));
        Assert.DoesNotContain("✅", spoken);
        Assert.DoesNotContain("🎉", spoken);
        Assert.DoesNotContain("**", spoken);
        Assert.DoesNotContain("`", spoken);
        Assert.Contains("VoicePipelineProvider.cs", spoken); // a file name is one word, not a boundary
        Assert.Contains("la PR", spoken);                    // the label of a link, not its address
        Assert.DoesNotContain("example.org", spoken);
    }

    [Fact]
    public void Versions_times_and_abbreviations_are_not_sentence_boundaries()
    {
        var one = Oralizer.Oralize(Corpus[0]);
        Assert.Contains(one, s => s.Contains("v0.3"));
        Assert.Contains(one, s => s.Contains("42 tests"));

        var time = Oralizer.Oralize(Corpus[4]);
        Assert.Contains(time, s => s.Contains("13 h 30"));

        var abbreviations = string.Join(" | ", Oralizer.Oralize(Corpus[7], new OralizerOptions { MinSentenceChars = 1 }));
        Assert.Contains("M. Dupont, Dr Martin, etc.", abbreviations);
        Assert.Contains("la version 3.2.", abbreviations);
        Assert.DoesNotContain("M. | Dupont", abbreviations);

        Assert.Equal(["Rendez-vous à 13 h 30 pour la revue.", "La note et le dépôt sont dans le chat."],
            Oralizer.Oralize(Corpus[4]));
    }

    [Fact]
    public void Lists_become_one_sentence_per_item_and_numbers_of_the_list_are_not_read()
    {
        var spoken = Oralizer.Oralize(Corpus[1], new OralizerOptions { MinSentenceChars = 1 });
        Assert.Contains(spoken, s => s.StartsWith("Le fichier config.json est lu au démarrage"));
        Assert.DoesNotContain(spoken, s => s.TrimStart().StartsWith("1"));
    }

    [Fact]
    public void A_long_sentence_is_cut_at_a_comma_not_in_the_middle_of_a_word()
    {
        var spoken = Oralizer.Oralize(Corpus[9]);
        Assert.True(spoken.Count >= 2);
        Assert.All(spoken, s => Assert.True(s.Length <= 205, s));
        var rebuilt = string.Join(" ", spoken);
        // No word is split: every word of the reading is a whole word of the reply.
        var words = Words(Corpus[9]).ToHashSet();
        Assert.All(Words(rebuilt), w => Assert.Contains(w, words));
    }

    [Fact]
    public void The_reading_stops_at_the_end_of_a_sentence()
    {
        var long1 = string.Join(" ", Enumerable.Range(1, 40).Select(i => $"Voici la phrase numéro {i} de cette réponse."));
        var spoken = Oralizer.Oralize(long1);
        Assert.All(spoken, s => Assert.EndsWith(".", s));
        Assert.True(spoken.Sum(s => s.Length) <= 520 + 60);
    }

    [Fact]
    public void Nova_s_truncation_marker_is_silent()
    {
        var spoken = Oralizer.Oralize("Voici le début de la réponse qui a été coupée en plein mo\n[The full answer remains available in chat.]");
        Assert.DoesNotContain(spoken, s => s.Contains("remains") || s.Contains("full answer"));
    }

    [Fact]
    public void Empty_and_non_prose_answers_are_silent()
    {
        Assert.Empty(Oralizer.Oralize("🎉✅"));
        Assert.Empty(Oralizer.Oralize("   "));
        Assert.Empty(Oralizer.Oralize(null));
    }

    [Fact]
    public void Truncated_markdown_does_not_break_the_walk()
    {
        foreach (var cut in new[] { "Un tableau :\n\n| a | b |\n|---|", "Du code :\n\n```python\nprint(", "Un lien [texte](https://exa", "**gras non fermé et `code" })
        {
            var spoken = Oralizer.Oralize(cut);
            Assert.NotEmpty(spoken);
        }
    }
}
