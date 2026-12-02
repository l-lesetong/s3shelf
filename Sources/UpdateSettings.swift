import Foundation
import SwiftUI

struct MacRelease: Sendable {
    let version: String
    let url: URL
    let isNewer: Bool

    static let installedVersion = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? ""
    private static let repository = "l-lesetong/s3shelf"
    private static let pageSize = 100

    private struct Version: Comparable {
        let numbers: [Int32]

        init?(_ value: String) {
            guard value.wholeMatch(of: #/v?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)/#) != nil else { return nil }
            let text = value.hasPrefix("v") ? value.dropFirst() : value[...]
            numbers = text.split(separator: ".").compactMap { Int32($0) }
            guard numbers.count == 3 else { return nil }
        }

        static func < (lhs: Self, rhs: Self) -> Bool {
            lhs.numbers.lexicographicallyPrecedes(rhs.numbers)
        }
    }

    private struct Release: Decodable {
        struct Asset: Decodable {
            let name: String
            let state: String
        }
        let tagName: String
        let draft: Bool
        let prerelease: Bool
        let assets: [Asset]

        var macVersion: Version? {
            guard !draft, !prerelease, assets.contains(where: { asset in
                let name = asset.name.lowercased()
                return asset.state == "uploaded" && (name.hasSuffix(".dmg") || name.hasSuffix("-macos.zip"))
            }) else { return nil }
            return Version(tagName)
        }
    }

    static func newest(using session: URLSession = .shared) async throws -> Self? {
        guard let installed = Version(installedVersion) else { throw UpdateCheckError.invalidVersion }
        var best: (Release, Version)?
        var page = 1
        let decoder = JSONDecoder()
        decoder.keyDecodingStrategy = .convertFromSnakeCase
        while true {
            let url = URL(string: "https://api.github.com/repos/\(repository)/releases?per_page=\(pageSize)&page=\(page)")!
            var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 12)
            request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
            request.setValue("2022-11-28", forHTTPHeaderField: "X-GitHub-Api-Version")
            request.setValue("s3Shelf/\(installedVersion) (macOS)", forHTTPHeaderField: "User-Agent")
            let (data, response) = try await session.data(for: request)
            guard let http = response as? HTTPURLResponse else { throw UpdateCheckError.badResponse }
            if http.statusCode == 429 || (http.statusCode == 403 && http.value(forHTTPHeaderField: "X-RateLimit-Remaining") == "0") {
                throw UpdateCheckError.rateLimited
            }
            guard http.statusCode == 200 else { throw UpdateCheckError.badResponse }
            let releases = try decoder.decode([Release].self, from: data)
            for release in releases {
                guard let version = release.macVersion else { continue }
                if best.map({ version > $0.1 }) ?? true { best = (release, version) }
            }
            guard http.value(forHTTPHeaderField: "Link")?.contains("rel=\"next\"") == true else { break }
            page += 1
        }
        guard let (release, version) = best else { return nil }
        return .init(version: version.numbers.map(String.init).joined(separator: "."),
                     url: URL(string: "https://github.com/\(repository)/releases/tag/\(release.tagName)")!,
                     isNewer: version > installed)
    }
}

private enum UpdateCheckError: LocalizedError {
    case invalidVersion, rateLimited, badResponse

    var errorDescription: String? {
        switch self {
        case .invalidVersion: "无法识别当前应用版本。"
        case .rateLimited: "GitHub 暂时限制了检查次数，请稍后重试。"
        case .badResponse: "GitHub 暂时无法提供版本信息，请稍后重试。"
        }
    }
}

struct UpdateSettings: View {
    @State private var check = 0
    @State private var checking = true
    @State private var release: MacRelease?
    @State private var status = ""

    var body: some View {
        Form {
            Section {
                LabeledContent("当前版本", value: MacRelease.installedVersion)
                if let release { LabeledContent("GitHub 最新版本", value: release.version) }
                HStack {
                    if checking {
                        ProgressView().controlSize(.small)
                        Text("正在检查更新…").foregroundStyle(.secondary)
                    } else {
                        Text(status).foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("检查更新") { check += 1 }
                        .disabled(checking)
                        .accessibilityIdentifier("check-for-updates")
                }
                if let release, release.isNewer {
                    Link("前往 GitHub 下载", destination: release.url)
                        .accessibilityIdentifier("download-update")
                }
            }
        }
        .formStyle(.grouped)
        .task(id: check) {
            checking = true
            release = nil
            defer { if !Task.isCancelled { checking = false } }
            do {
                let latest = try await MacRelease.newest()
                try Task.checkCancellation()
                release = latest
                status = latest.map { $0.isNewer ? "有新版本可下载。" : "没有可用更新。" }
                    ?? "GitHub 暂无 macOS 正式安装包。"
            } catch let error as UpdateCheckError {
                if !Task.isCancelled { status = error.localizedDescription }
            } catch {
                if !Task.isCancelled { status = "检查更新失败，请检查网络后重试。" }
            }
        }
    }
}
