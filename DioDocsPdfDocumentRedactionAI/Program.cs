// PDF内の人名・電話番号・メールアドレスをMicrosoft Foundry上のモデルで検出し、
// DioDocs for PDFで墨消しするコンソールアプリ
//
// 使い方:
//   dotnet run [--dry-run]
//
// --dry-run: 墨消し注釈を追加するだけで適用しない（確認用）

using System.ClientModel;
using System.Drawing;
using System.Text.Json;
using GrapeCity.Documents.Common;
using GrapeCity.Documents.Pdf;
using GrapeCity.Documents.Pdf.Annotations;
using OpenAI;
using OpenAI.Chat;

string inputPath = "input.pdf";
string outputPath = "output.pdf";
bool dryRun = args.Contains("--dry-run");

string endpoint = "https://<リソース名>.openai.azure.com/openai/v1";
string deploymentname = "モデル名";
string apiKey = "APIキー";

// Microsoft Foundryのモデルに接続
ChatClient chat = new(
    model: deploymentname,
    credential: new ApiKeyCredential(apiKey),
    options: new OpenAIClientOptions
    {
        Endpoint = new Uri(endpoint)
    });

// PDFを読み込み、ページごとにテキストを抽出して人名・電話番号・メールアドレスを検出
var doc = new GcPdfDocument();
using var inputStream = File.OpenRead(inputPath);
doc.Load(inputStream);

// 複数ページや分割チャンクで検出された同じ文字列を、墨消し処理の重複から除外
var names = new HashSet<string>(StringComparer.Ordinal);
var phones = new HashSet<string>(StringComparer.Ordinal);
var emails = new HashSet<string>(StringComparer.Ordinal);

// ページごとにテキストを抽出してFoundryのモデルに渡し、個人情報を検出
for (int i = 0; i < doc.Pages.Count; i++)
{
    // テキストを抽出
    string text = doc.Pages[i].GetText();
    if (string.IsNullOrWhiteSpace(text))
    {
        Console.WriteLine($"ページ {i + 1}: テキストなし（スキャン画像の可能性）。スキップします。");
        continue;
    }

    // ページ単位で個人情報を検出
    var found = await DetectPersonalInfoAsync(chat, text);

    // 検出結果を集計
    Console.WriteLine($"ページ {i + 1}: 人名 {found.Names.Count} / 電話番号 {found.Phones.Count} / メール {found.Emails.Count} 件検出");

    // 重複を除きつつ集計
    names.UnionWith(found.Names);
    phones.UnionWith(found.Phones);
    emails.UnionWith(found.Emails);
}

// 検出結果を表示
PrintList("人名", names);
PrintList("電話番号", phones);
PrintList("メールアドレス", emails);

// 検出した文字列をPDF上で検索し、墨消し注釈を追加
// 検出対象を結合して最終的な重複も除外し、同じ文字列へ複数の注釈を付けない。
int marked = 0; // 墨消し注釈を追加した件数
foreach (string target in names.Concat(phones).Concat(emails).Distinct())
{
    // PDF内で文字列を検索
    var hits = doc.FindText(new FindTextParams(target, false, false), null);
    foreach (var hit in hits)
    {
        // 墨消し注釈を追加
        var annotation = new RedactAnnotation
        {
            Area = new List<Quadrilateral>(hit.Bounds),
            OverlayFillColor = Color.Black,
            MarkBorderColor = Color.Red,
        };
        doc.Pages[hit.PageIndex].Annotations.Add(annotation);

        // 墨消し注釈を追加した件数をカウント
        marked++;
    }
}

// 検出結果の件数を表示
Console.WriteLine($"墨消し注釈を追加: {marked} 箇所");

// 墨消しを適用（元のテキストはPDFから削除）
if (!dryRun)
{
    // 墨消しを適用
    doc.Redact();
}
else
{
    Console.WriteLine("--dry-run: 墨消しは適用せず、注釈のみ保存します。");
}

// PDFファイルに保存
doc.Save(outputPath);
Console.WriteLine($"保存しました: {outputPath}");
return 0;

// 検出結果の件数と内容をコンソールへまとめて表示
static void PrintList(string label, HashSet<string> items)
{
    Console.WriteLine($"検出した{label}: {items.Count} 件");
    foreach (var item in items) Console.WriteLine($"  - {item}");
}

static async Task<PersonalInfo> DetectPersonalInfoAsync(ChatClient chat, string text)
{
    // Microsoft Foundryモデルからの応答を制約するためのJSONスキーマ定義
    const string schema = """
    {
      "type": "object",
      "properties": {
        "names":  { "type": "array", "items": { "type": "string" } },
        "phones": { "type": "array", "items": { "type": "string" } },
        "emails": { "type": "array", "items": { "type": "string" } }
      },
      "required": ["names", "phones", "emails"],
      "additionalProperties": false
    }
    """;

    // PDFから抽出したテキストをMicrosoft Foundryモデルに渡して個人情報を検出するためのプロンプト
    var messages = new List<ChatMessage>
    {
        new SystemChatMessage(
            "あなたはPDF文書から個人情報を検出するアシスタントです。" +
            "与えられたテキストに含まれる次の3種類をすべて抽出してください。" +
            "names: 人の氏名。会社名・製品名・地名・役職のみの語は含めない。姓のみ・名のみでも人名であれば含める。" +
            "phones: 電話番号・携帯電話番号・FAX番号（国際表記を含む）。" +
            "emails: メールアドレス。" +
            "共通ルール: (1) 文書中に現れる表記をそのまま、一字一句変えずに返す（ハイフン・空白・括弧・改行も原文どおり）。" +
            "(2) 重複は除く。(3) 該当がなければ空配列を返す。"),
        new UserChatMessage(text) // PDFから抽出したテキスト
    };

    // Microsoft Foundryモデルに問い合わせる際のオプションを設定
    var options = new ChatCompletionOptions
    {
        // JSON形式での応答を要求
        ResponseFormat = ChatResponseFormat.CreateJsonSchemaFormat(
            jsonSchemaFormatName: "personal_info",
            jsonSchema: BinaryData.FromString(schema),
            jsonSchemaIsStrict: true)
    };

    // Microsoft Foundryモデルに問い合わせて個人情報を検出
    ChatCompletion completion = await chat.CompleteChatAsync(messages, options);

    // 応答のJSONを解析して検出された個人情報をPersonalInfoオブジェクトに変換
    using var json = JsonDocument.Parse(completion.Content[0].Text);
    var root = json.RootElement;

    return new PersonalInfo(
        ReadStrings(root, "names", minLength: 2), // 1文字だけの場合は過剰な墨消しを招くため人名から除外
        ReadStrings(root, "phones", minLength: 1),
        ReadStrings(root, "emails", minLength: 1)
        );
}

// JSON配列を検証し、空文字や指定文字数未満の誤検出を除外してリストを作成
static List<string> ReadStrings(JsonElement root, string property, int minLength)
{
    // 空白だけの値や指定文字数未満の値を除外し、採用した文字列は原文のまま保持
    var result = new List<string>();
    foreach (var item in root.GetProperty(property).EnumerateArray())
    {
        string? s = item.GetString();
        if (!string.IsNullOrWhiteSpace(s) && s.Trim().Length >= minLength) result.Add(s);
    }
    return result;
}

// 検出結果を格納するレコード
record PersonalInfo(List<string> Names, List<string> Phones, List<string> Emails);