import Foundation

/// 界面语言。代码里直接写中文，其他语言的译文在 lang/strings.json，和 Windows 版共用。
enum Lang {
    /// 可选的语言，空 = 跟随系统
    static let choices: [(code: String, name: String)] = [("", "跟随系统"), ("zh", "简体中文"), ("en", "English"), ("ja", "日本語")]

    /// 实际使用的语言：zh、en 或 ja
    private(set) static var code = "zh"

    private static let texts: [String: [String]] = {
        guard let url = Bundle.main.url(forResource: "strings", withExtension: "json"),
              let data = try? Data(contentsOf: url),
              let all = try? JSONDecoder().decode([String: [String: [String]]].self, from: data) else { return [:] }
        return all["text"] ?? [:]
    }()

    static func set(_ choice: String) {
        let wanted = choice.isEmpty ? String((Locale.preferredLanguages.first ?? "en").prefix(2)) : choice
        code = ["zh", "ja"].contains(wanted) ? wanted : "en"
    }

    static func text(_ zh: String) -> String {
        guard code != "zh", let found = texts[zh], found.count == 2 else { return zh }
        return code == "en" ? found[0] : found[1]
    }

    /// 厂商表里写的是「Logitech 罗技」，其他语言只留英文
    static func vendor(_ name: String) -> String {
        guard code != "zh" else { return name }
        return name.replacingOccurrences(of: "[\\u4e00-\\u9fff]+", with: "", options: .regularExpression)
            .trimmingCharacters(in: .whitespaces)
    }
}

/// 取当前语言的文字，{0}、{1} 依次换成参数
func T(_ zh: String, _ args: Any...) -> String {
    var result = Lang.text(zh)
    for (index, value) in args.enumerated() {
        result = result.replacingOccurrences(of: "{\(index)}", with: "\(value)")
    }
    return result
}
