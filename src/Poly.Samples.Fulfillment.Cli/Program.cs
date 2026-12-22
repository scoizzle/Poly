using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

using Fulfillment;

using Poly.Samples.Fulfillment.Cli;

// Exit codes: 0 every order accepted, 1 a domain rule rejected something, 2 bad input or usage.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var json = new JsonSerializerOptions(JsonSerializerOptions.Strict) {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    NewLine = "\n",
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    Converters = {
        new ExactEnumConverter<Step>(JsonNamingPolicy.CamelCase.ConvertName),
        new ExactEnumConverter<ServiceLevel>(name => name),
        new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false),
    },
};

try {
    var (path, text) = ParseArguments(args);
    using var input = path == "-" ? Console.OpenStandardInput() : File.OpenRead(path);
    var request = JsonSerializer.Deserialize<Request>(input, json) ?? throw new InputException("the request is null");
    request.Validate();

    var result = Fulfiller.Run(request);
    using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { NewLine = "\n" };
    if (text)
        TextReport.Write(output, result);
    else
        output.WriteLine(JsonSerializer.Serialize(result, json));
    return result.HasRejection ? 1 : 0;
}
catch (Exception ex) when (ex is InputException or JsonException or IOException or UnauthorizedAccessException) {
    Console.Error.WriteLine("error: " + ex.Message.ReplaceLineEndings(" "));
    return 2;
}

static (string Path, bool Text) ParseArguments(string[] args) {
    const string usage = "usage: <request.json | -> [--format json|text]";
    string? path = null;
    var format = "json";
    for (var i = 0; i < args.Length; i++) {
        if (args[i] == "--format" && i + 1 < args.Length)
            format = args[++i];
        else if (path is null && args[i].Length > 0 && (args[i] == "-" || args[i][0] != '-'))
            path = args[i];
        else
            throw new InputException(usage);
    }
    return path is not null && format is "json" or "text" ? (path!, format == "text") : throw new InputException(usage);
}
