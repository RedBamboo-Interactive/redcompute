using System.Text.RegularExpressions;

namespace RedCompute.Plugin.VoicePipeline.Text;

/// <summary>
/// Every sentence the provider says that is not a sentence of Nova's reply, in French. The "fixed lexicon" of the
/// oralization rule (the words said are included in the words received, plus this lexicon) is the words of these.
/// </summary>
internal static class Phrases
{
    public const string Wait = "Un instant, je regarde ça.";
    public const string Thinking = "Je réfléchis encore à ta demande.";
    public const string Failed = "Je n'ai pas réussi à terminer cette demande. Le détail est dans le chat.";
    public const string NovaSilent = "Je n'ai pas encore de réponse. Elle arrivera dans le chat.";
    public const string RateLimited = "Doucement, je ne peux pas transmettre autant de demandes à la suite.";
    public const string NotHeard = "Je n'ai pas réussi à t'entendre. Peux-tu répéter ?";

    // Pieces of an oralized reply.
    public const string SeeChat = "La suite est dans le chat.";
    public const string CodeInChat = "Il y a un extrait de code dans le chat.";
    public const string TableInChat = "Il y a un tableau dans le chat.";
    public const string RepliedInChat = "J'ai répondu dans le chat.";
    public const string Link = "un lien";
    public const string Image = "une image";
    public const string InlineCode = "un extrait de code";

    public static readonly IReadOnlyList<string> All =
    [
        Wait, Thinking, Failed, NovaSilent, RateLimited, NotHeard,
        SeeChat, CodeInChat, TableInChat, RepliedInChat, Link, Image, InlineCode,
    ];

    private static readonly Regex Word = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled);

    public static IEnumerable<string> Words(string text)
        => Word.Matches(text).Select(m => m.Value.ToLowerInvariant());

    /// <summary>
    /// The sentences the oralizer adds on its own to a reply: a reply is checked against these as whole sentences, never word by word,
    /// so a word of them (a negation such as "pas") can not stand in for a word dropped from Nova's reply.
    /// </summary>
    public static readonly IReadOnlySet<string> FixedSentences = new[] { SeeChat, CodeInChat, TableInChat, RepliedInChat }.ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The only words the oralizer puts INSIDE a sentence of a reply: the mentions that replace a link, an image or a long
    /// piece of inline code. Nothing here is a function word that changes meaning.
    /// </summary>
    public static readonly IReadOnlySet<string> Lexicon = new[] { Link, Image, InlineCode }.SelectMany(Words).ToHashSet();

    /// <summary>The French sentence for a delegation update that carries no text to read (<c>failed</c>, <c>thinking</c>).</summary>
    public static string? ForKind(string kind) => kind switch
    {
        "failed" => Failed,
        "thinking" => Thinking,
        _ => null,
    };
}

internal sealed record VoicePhrasing(string Wait, string Thinking, string Failed, string NoReply,
    string RateLimited, string NotHeard, string SeeChat, string CodeInChat,
    string TableInChat, string RepliedInChat, string Link, string Image, string InlineCode)
{
    public static readonly VoicePhrasing French = new(
        Phrases.Wait, Phrases.Thinking, Phrases.Failed, Phrases.NovaSilent, Phrases.RateLimited, Phrases.NotHeard,
        Phrases.SeeChat, Phrases.CodeInChat, Phrases.TableInChat, Phrases.RepliedInChat, Phrases.Link, Phrases.Image, Phrases.InlineCode);
    private static readonly VoicePhrasing English = new(
        "One moment, I'll check.", "I'm still working on that.",
        "I couldn't finish that request. The details are in the chat.",
        "I don't have a reply yet. It will appear in the chat.",
        "Please give me a moment between requests.", "I didn't catch that. Could you say it again?",
        "The rest is in the chat.", "There's a code snippet in the chat.",
        "There's a table in the chat.", "I've replied in the chat.", "a link", "an image", "a code snippet");
    private static readonly VoicePhrasing Chinese = new(
        "稍等，我看一下。", "我还在处理你的请求。", "我没能完成这个请求，详情在聊天里。",
        "还没有回复，稍后会显示在聊天里。", "请稍等再发下一个请求。", "我没听清，你能再说一遍吗？",
        "其余内容在聊天里。", "聊天里有一段代码。", "聊天里有一个表格。", "我已在聊天里回复。", "一个链接", "一张图片", "一段代码");
    private static readonly VoicePhrasing Japanese = new(
        "少し待ってください。確認します。", "まだ対応中です。", "完了できませんでした。詳細はチャットにあります。",
        "まだ返信はありません。チャットに表示されます。", "次のリクエストまで少し待ってください。",
        "聞き取れませんでした。もう一度お願いします。", "続きはチャットにあります。",
        "チャットにコードがあります。", "チャットに表があります。", "チャットに返信しました。", "リンク", "画像", "コード");
    private static readonly VoicePhrasing Korean = new(
        "잠깐만요. 확인해 볼게요.", "아직 처리하고 있어요.", "요청을 완료하지 못했어요. 자세한 내용은 채팅에 있어요.",
        "아직 답변이 없어요. 채팅에 표시될 거예요.", "다음 요청까지 잠시 기다려 주세요.", "잘 못 들었어요. 다시 말해 주시겠어요?",
        "나머지는 채팅에 있어요.", "채팅에 코드가 있어요.", "채팅에 표가 있어요.", "채팅에 답변했어요.", "링크", "이미지", "코드");

    public static VoicePhrasing ForLanguage(string? code) => code?.ToLowerInvariant() switch
    {
        "en" => English,
        "zh" => Chinese,
        "ja" => Japanese,
        "ko" => Korean,
        _ => French,
    };
}
