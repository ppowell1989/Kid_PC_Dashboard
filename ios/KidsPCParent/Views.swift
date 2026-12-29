import SwiftUI
import UIKit
import WebKit

struct RootView: View {
    @EnvironmentObject var hub: HubStore

    var body: some View {
        ZStack {
            HubWebView.page.ignoresSafeArea()           // the dashboard's own background, up behind the clock and battery
            if let url = hub.current {
                HubWebView(base: url)
                    .ignoresSafeArea(.container, edges: .bottom)
            } else if !hub.editing {
                ProgressView("Finding your hub…")
            }
            if hub.unreachable && !hub.editing {
                Unreachable()
            }
        }
        .sheet(isPresented: $hub.editing) { SetupView().interactiveDismissDisabled(!hub.configured) }
        .onAppear { hub.connect() }
    }
}

/// The hub didn't answer at either address.
struct Unreachable: View {
    @EnvironmentObject var hub: HubStore

    var body: some View {
        VStack(spacing: 16) {
            Image(systemName: "wifi.exclamationmark").font(.system(size: 44)).foregroundStyle(.secondary)
            Text("Can't reach the hub").font(.title2.bold())
            Text(hub.awayAddress.isEmpty
                 ? "The hub answers on your home Wi-Fi. Alerts still arrive anywhere; to open them away from home, add an outside address."
                 : "Neither the home nor the outside address answered. Check the Wi-Fi or try again in a minute.")
                .multilineTextAlignment(.center).foregroundStyle(.secondary)
            Button("Try again") { hub.connect() }.buttonStyle(.borderedProminent)
            Button("Change the hub's address") { hub.editing = true }
        }
        .padding(32)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(.background)
    }
}

/// First start (and "Change the hub's address"): where the hub is.
struct SetupView: View {
    @EnvironmentObject var hub: HubStore
    @State private var home = ""
    @State private var away = ""
    @State private var checking = false
    @State private var problem = ""

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    TextField("192.168.1.50:8088", text: $home)
                        .keyboardType(.URL).textInputAutocapitalization(.never).autocorrectionDisabled()
                } header: { Text("Hub address at home") } footer: {
                    Text("The address you open the parent dashboard at on your home Wi-Fi.")
                }
                Section {
                    TextField("https://kids.example.com (optional)", text: $away)
                        .keyboardType(.URL).textInputAutocapitalization(.never).autocorrectionDisabled()
                } header: { Text("Away from home") } footer: {
                    Text("Only if your hub can be reached from outside the house. Alerts arrive anywhere either way.")
                }
                if !problem.isEmpty {
                    Section { Text(problem).foregroundStyle(.red) }
                }
                Section {
                    Button {
                        Task { await save() }
                    } label: {
                        HStack { Text("Connect"); if checking { Spacer(); ProgressView() } }
                    }
                    .disabled(checking || (home.isEmpty && away.isEmpty))
                }
            }
            .navigationTitle("GameBoundaries")
            .toolbar {
                if hub.configured { ToolbarItem(placement: .cancellationAction) { Button("Cancel") { hub.editing = false } } }
            }
        }
        .onAppear { home = hub.homeAddress; away = hub.awayAddress }
    }

    private func save() async {
        problem = ""
        let h = HubStore.url(from: home, secure: false), a = HubStore.url(from: away, secure: true)
        if (!home.isEmpty && h == nil) || (!away.isEmpty && a == nil) { problem = "That address doesn't look right."; return }
        checking = true
        var ok = false
        for u in [h, a].compactMap({ $0 }) where await HubStore.answers(u, timeout: 6) { ok = true; break }
        checking = false
        if !ok {
            problem = "No hub answered there. On the home Wi-Fi, check the address and allow GameBoundaries to use the local network (iPhone Settings, Privacy, Local Network)."
            return
        }
        hub.homeAddress = home.trimmingCharacters(in: .whitespaces)
        hub.awayAddress = away.trimmingCharacters(in: .whitespaces)
        hub.current = nil
        hub.editing = false
        hub.connect()
    }
}

/// The hub's own parent dashboard. Pages on the hub stay in the app; store pages, Google sign-in and other
/// outside links open in Safari.
struct HubWebView: UIViewRepresentable {
    let base: URL
    /// The dashboard's page colour (--bg in app.css), so the edges of the screen match the page in light and dark mode.
    static let page = Color(red: 0xe2 / 255, green: 0xed / 255, blue: 0xff / 255)
    @MainActor private var hub: HubStore { HubStore.shared }

    func makeCoordinator() -> Coordinator { Coordinator(hub: hub) }

    func makeUIView(context: Context) -> WKWebView {
        let cfg = WKWebViewConfiguration()
        cfg.websiteDataStore = .default()               // the parent stays signed in between starts
        cfg.applicationNameForUserAgent = "KidsPCParent/1"
        cfg.allowsInlineMediaPlayback = true
        cfg.mediaTypesRequiringUserActionForPlayback = []
        cfg.userContentController.add(PageMessages(), name: "kidspc")
        let wv = WKWebView(frame: .zero, configuration: cfg)
        wv.navigationDelegate = context.coordinator
        wv.uiDelegate = context.coordinator
        wv.allowsBackForwardNavigationGestures = true   // every page of the dashboard has its own address, so a swipe from the edge goes back
        wv.isOpaque = false                             // no white flash before the page paints, none when pulling past an edge
        wv.backgroundColor = UIColor(Self.page)
        wv.scrollView.backgroundColor = UIColor(Self.page)
        wv.underPageBackgroundColor = UIColor(Self.page)
        // The page keeps clear of the home bar itself (env(safe-area-inset-bottom) in app.css). With .automatic iOS added
        // its own gap too, but only on pages long enough to scroll, so the tab bar moved up and down between tabs.
        wv.scrollView.contentInsetAdjustmentBehavior = .never
        let refresh = UIRefreshControl()
        refresh.addTarget(context.coordinator, action: #selector(Coordinator.pulled(_:)), for: .valueChanged)
        wv.scrollView.refreshControl = refresh
        #if DEBUG
        if #available(iOS 16.4, *) { wv.isInspectable = true }
        #endif
        hub.webView = wv
        context.coordinator.base = base
        wv.load(URLRequest(url: start()))
        return wv
    }

    func updateUIView(_ wv: WKWebView, context: Context) {
        if context.coordinator.base != base {           // switched between the home and outside address
            context.coordinator.base = base
            wv.load(URLRequest(url: start()))
        }
    }

    /// What the dashboard asks the app for: a small tap when something was done, and the hub's address screen
    /// (Settings, This iPhone).
    final class PageMessages: NSObject, WKScriptMessageHandler {
        func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
            guard message.frameInfo.isMainFrame, let what = message.body as? String else { return }
            switch what {
            case "tap": UIImpactFeedbackGenerator(style: .light).impactOccurred()
            case "setup": HubStore.shared.editing = true
            default: break
            }
        }
    }

    private func start() -> URL {
        let link = hub.takePendingLink() ?? ""
        return URL(string: base.absoluteString + "/" + link) ?? base
    }

    @MainActor
    final class Coordinator: NSObject, WKNavigationDelegate, WKUIDelegate {
        let hub: HubStore
        var base: URL?
        init(hub: HubStore) { self.hub = hub }

        @objc func pulled(_ sender: UIRefreshControl) {
            // Fresh data for the page on screen, without losing the place on it; a full reload if the page didn't load.
            hub.webView?.evaluateJavaScript("typeof loadPage === 'function' ? (loadPage(), true) : false") { [weak self] done, _ in
                if done as? Bool != true { self?.hub.webView?.reload() }
            }
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.8) { sender.endRefreshing() }
        }

        private func onHub(_ url: URL) -> Bool {
            guard let base else { return false }
            return url.host == base.host && url.port == base.port
        }

        func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction) async -> WKNavigationActionPolicy {
            guard let url = action.request.url else { return .allow }
            if ["about", "blob", "data"].contains(url.scheme ?? "") || onHub(url) { return .allow }
            _ = await UIApplication.shared.open(url)
            return .cancel
        }

        // target="_blank" links (the store's checkout, invite links): Safari.
        func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                     for action: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
            if let url = action.request.url, url.scheme?.hasPrefix("http") == true {
                if onHub(url) { webView.load(action.request) } else { UIApplication.shared.open(url) }
            }
            return nil
        }

        func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
            Task { @MainActor in
                hub.unreachable = false
                hub.registerPush()
                if let link = hub.takePendingLink() { hub.open(link: link) }
            }
        }

        func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
            Task { @MainActor in hub.connect() }
        }

        // Voice calls on the dashboard use the microphone: WebKit's default asks the parent once (Info.plist has the reason).

        // The dashboard's own confirm/alert boxes (it mostly uses its own sheets, but just in case).
        func webView(_ webView: WKWebView, runJavaScriptAlertPanelWithMessage message: String,
                     initiatedByFrame frame: WKFrameInfo) async {
            _ = await present(message, cancel: false)
        }

        func webView(_ webView: WKWebView, runJavaScriptConfirmPanelWithMessage message: String,
                     initiatedByFrame frame: WKFrameInfo) async -> Bool {
            await present(message, cancel: true)
        }

        private func present(_ message: String, cancel: Bool) async -> Bool {
            await withCheckedContinuation { (done: CheckedContinuation<Bool, Never>) in
                let a = UIAlertController(title: nil, message: message, preferredStyle: .alert)
                if cancel { a.addAction(UIAlertAction(title: "Cancel", style: .cancel) { _ in done.resume(returning: false) }) }
                a.addAction(UIAlertAction(title: "OK", style: .default) { _ in done.resume(returning: true) })
                let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
                guard var top = scenes.compactMap({ $0.keyWindow }).first?.rootViewController else {
                    done.resume(returning: false); return
                }
                while let p = top.presentedViewController { top = p }
                top.present(a, animated: true)
            }
        }
    }
}
