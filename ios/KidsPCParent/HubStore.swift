import Foundation
import UIKit
import UserNotifications
import WebKit

/// Where the hub is, which address works right now (home Wi-Fi or the outside address), and the bridge between
/// Apple push and the hub: the push token is handed to the hub from inside the signed-in dashboard, so it lands on
/// the right parent without the app ever holding a password.
@MainActor
final class HubStore: ObservableObject {
    static let shared = HubStore()

    @Published var homeAddress: String { didSet { UserDefaults.standard.set(homeAddress, forKey: "home") } }
    @Published var awayAddress: String { didSet { UserDefaults.standard.set(awayAddress, forKey: "away") } }
    /// The address the dashboard is loaded from; nil until one answers.
    @Published var current: URL?
    @Published var unreachable = false
    @Published var editing = false
    @Published var alertsAllowed = true
    @Published var pushProblem = ""
    @Published var pushToken: String? { didSet { registerPush() } }

    weak var webView: WKWebView?
    private var pendingLink: String?

    var configured: Bool { !homeAddress.isEmpty || !awayAddress.isEmpty }

    private init() {
        homeAddress = UserDefaults.standard.string(forKey: "home") ?? ""
        awayAddress = UserDefaults.standard.string(forKey: "away") ?? ""
        editing = !configured
    }

    /// "192.168.1.50:8088" → http://192.168.1.50:8088 ; "kids.example.com" → https://kids.example.com
    static func url(from text: String, secure: Bool) -> URL? {
        var t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if t.isEmpty { return nil }
        if !t.contains("://") { t = (secure ? "https://" : "http://") + t }
        while t.hasSuffix("/") { t.removeLast() }
        guard let u = URL(string: t), u.host != nil else { return nil }
        return u
    }

    var candidates: [URL] {
        [Self.url(from: homeAddress, secure: false), Self.url(from: awayAddress, secure: true)].compactMap { $0 }
    }

    static func answers(_ base: URL, timeout: TimeInterval) async -> Bool {
        var req = URLRequest(url: base.appendingPathComponent("healthz"))
        req.timeoutInterval = timeout
        req.cachePolicy = .reloadIgnoringLocalCacheData
        guard let (_, resp) = try? await URLSession.shared.data(for: req) else { return false }
        return (resp as? HTTPURLResponse)?.statusCode == 200
    }

    /// The first address that answers: home first (fast on the Wi-Fi), then the outside one.
    func pickAddress() async -> URL? {
        for (i, u) in candidates.enumerated() {
            if await Self.answers(u, timeout: i == 0 && candidates.count > 1 ? 2.5 : 8) { return u }
        }
        return nil
    }

    func connect() {
        guard configured else { editing = true; return }
        Task {
            let u = await pickAddress()
            unreachable = (u == nil)
            if let u, u != current { current = u }
            else if u != nil { reloadIfShowing() }
        }
    }

    func becameActive() {
        if configured { connect() }
        registerPush()
    }

    func reloadIfShowing() {
        webView?.evaluateJavaScript("typeof refresh === 'function' && refresh().catch(() => {})")
    }

    /// From a tapped alert: show that page of the dashboard (#requests, #activity…).
    func open(link: String) {
        guard !link.isEmpty else { return }
        if let wv = webView, wv.url != nil, current != nil {
            let safe = link.replacingOccurrences(of: "'", with: "")
            wv.evaluateJavaScript("location.hash = '\(safe)'; typeof goHash === 'function' && goHash();")
        } else {
            pendingLink = link
        }
    }

    func takePendingLink() -> String? {
        defer { pendingLink = nil }
        return pendingLink
    }

    // MARK: push token → hub

    #if DEBUG
    static let pushEnv = "sandbox"       // run from Xcode
    #else
    static let pushEnv = "production"    // TestFlight and the App Store
    #endif

    /// Signs this phone up for alerts. Runs inside the dashboard page, so it carries the parent's own sign-in; if
    /// nobody is signed in yet it does nothing and runs again after sign-in (every page load calls it).
    func registerPush() {
        guard let token = pushToken, let wv = webView, wv.url != nil else { return }
        let body: [String: Any] = ["token": token, "env": Self.pushEnv,
                                   "bundle_id": Bundle.main.bundleIdentifier ?? "", "name": UIDevice.current.model]
        let js = """
        const r = await fetch('/api/parent/push/register', {method: 'POST', credentials: 'same-origin',
            headers: {'content-type': 'application/json'}, body: JSON.stringify(body)});
        if (!r.ok) return {badge: -1, away: ''};
        const badge = (await r.json()).badge;
        let away = '';
        try { const x = await fetch('/api/parent/remote', {credentials: 'same-origin'}); if (x.ok) away = (await x.json()).address || ''; } catch (e) {}
        return {badge, away};
        """
        wv.callAsyncJavaScript(js, arguments: ["body": body], in: nil, in: .page) { [weak self] result in
            guard case .success(let v) = result, let d = v as? [String: Any] else { return }
            if let n = (d["badge"] as? NSNumber)?.intValue, n >= 0 {
                UNUserNotificationCenter.current().setBadgeCount(n)
            }
            // The hub knows its own outside address (Cloudflare tunnel): fill in "Away from home" by itself.
            if let away = d["away"] as? String, away.hasPrefix("https://"), let self, self.awayAddress.isEmpty {
                self.awayAddress = away
            }
        }
    }

    // MARK: Yes / No from the lock screen

    /// Answers a time or website request without opening the app, with the dashboard's own sign-in cookie.
    func answer(request id: Int, approve: Bool, what: String) async {
        var ok = false
        if let base = await pickAddress() {
            let cookies = await WKWebsiteDataStore.default().httpCookieStore.allCookies()
            var req = URLRequest(url: base.appendingPathComponent("api/parent/requests/\(id)"))
            req.httpMethod = "POST"
            req.timeoutInterval = 15
            req.setValue("application/json", forHTTPHeaderField: "content-type")
            let mine = cookies.filter { base.host?.hasSuffix($0.domain.trimmingCharacters(in: CharacterSet(charactersIn: "."))) ?? false }
            for (k, v) in HTTPCookie.requestHeaderFields(with: mine) { req.setValue(v, forHTTPHeaderField: k) }
            req.httpBody = try? JSONSerialization.data(withJSONObject: ["approve": approve])
            if let (_, resp) = try? await URLSession.shared.data(for: req), let code = (resp as? HTTPURLResponse)?.statusCode {
                ok = code == 200 || code == 409      // 409: the other parent already answered it
            }
        }
        let note = UNMutableNotificationContent()
        note.title = ok ? (approve ? "Said yes" : "Said no") : "Couldn't answer"
        note.body = ok ? what : "The hub didn't answer. Open GameBoundaries to answer from Requests."
        note.userInfo = ["link": "#requests"]
        note.categoryIdentifier = "OPEN"
        try? await UNUserNotificationCenter.current().add(
            UNNotificationRequest(identifier: "answer-\(id)", content: note, trigger: nil))
        reloadIfShowing()
    }
}
