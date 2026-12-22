import SwiftUI
import UIKit
import UserNotifications

/// Kids PC for parents: the hub's own dashboard in a full-screen web view, plus what only an app can do —
/// alerts on the lock screen from the hub (Apple push), Yes/No on a time or website request right from the alert,
/// and the number of things waiting for you on the icon.
@main
struct KidsPCParentApp: App {
    @UIApplicationDelegateAdaptor(AppDelegate.self) var delegate
    @StateObject private var hub = HubStore.shared
    @Environment(\.scenePhase) private var phase

    var body: some Scene {
        WindowGroup {
            RootView()
                .environmentObject(hub)
                .onChange(of: phase) { _, now in
                    if now == .active { hub.becameActive() }
                }
        }
    }
}

final class AppDelegate: NSObject, UIApplicationDelegate {
    let notifications = NotificationHandler()

    func application(_ application: UIApplication,
                     didFinishLaunchingWithOptions launchOptions: [UIApplication.LaunchOptionsKey: Any]? = nil) -> Bool {
        let center = UNUserNotificationCenter.current()
        center.delegate = notifications
        // A time or website request carries Yes and No on the alert itself; everything else just opens the dashboard.
        let yes = UNNotificationAction(identifier: NotificationHandler.yes, title: "Yes", options: [.authenticationRequired])
        let no = UNNotificationAction(identifier: NotificationHandler.no, title: "No", options: [.destructive, .authenticationRequired])
        center.setNotificationCategories([
            UNNotificationCategory(identifier: "REQUEST", actions: [yes, no], intentIdentifiers: [], options: []),
            UNNotificationCategory(identifier: "OPEN", actions: [], intentIdentifiers: [], options: []),
        ])
        center.requestAuthorization(options: [.alert, .sound, .badge]) { granted, _ in
            Task { @MainActor in HubStore.shared.alertsAllowed = granted }
        }
        application.registerForRemoteNotifications()
        return true
    }

    func application(_ application: UIApplication, didRegisterForRemoteNotificationsWithDeviceToken deviceToken: Data) {
        HubStore.shared.pushToken = deviceToken.map { String(format: "%02x", $0) }.joined()
    }

    func application(_ application: UIApplication, didFailToRegisterForRemoteNotificationsWithError error: Error) {
        HubStore.shared.pushProblem = error.localizedDescription
    }
}

/// What happens when an alert arrives with the app open, or the parent taps it (or its Yes / No).
///
/// These use the completion-handler forms on purpose. iOS calls this delegate on a background queue, and the
/// `async` forms then finish (call iOS back) off the main thread, which crashed the app every time an alert was
/// tapped. Here every bit of work hops to the main thread, and iOS is called back from the main thread too.
final class NotificationHandler: NSObject, UNUserNotificationCenterDelegate {
    static let yes = "YES", no = "NO"

    // An alert that arrives while the app is open still shows as a banner, and the dashboard refreshes.
    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification,
                                withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void) {
        DispatchQueue.main.async {
            HubStore.shared.reloadIfShowing()
            completionHandler([.banner, .list, .sound, .badge])
        }
    }

    func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse,
                                withCompletionHandler completionHandler: @escaping () -> Void) {
        let info = response.notification.request.content.userInfo
        let link = info["link"] as? String ?? ""
        // The hub sends the id as a JSON number; accept a string too rather than dropping the Yes / No.
        let rid = (info["request_id"] as? NSNumber)?.intValue ?? (info["request_id"] as? String).flatMap { Int($0) }
        let action = response.actionIdentifier
        let title = response.notification.request.content.title
        let done: @Sendable () -> Void = { DispatchQueue.main.async { completionHandler() } }
        if (action == Self.yes || action == Self.no), let rid {
            Task { @MainActor in
                await HubStore.shared.answer(request: rid, approve: action == Self.yes, what: title)
                done()
            }
        } else {
            DispatchQueue.main.async {
                HubStore.shared.open(link: link)
                completionHandler()
            }
        }
    }
}
