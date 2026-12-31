/// Whether the user could be reading a conversation at this moment. It decides
/// whether a message arriving now needs a notification.
///
/// Having the window open is not enough. macOS counted a window sitting behind
/// another app as being read, so a message to the selected conversation arrived
/// without a sound. Windows applies the same rule: see ReadingState.cs.
enum ReadingState {
    static func isReading(conversation: String,
                          selected: String?,
                          appActive: Bool,
                          windowOnScreen: Bool) -> Bool {
        appActive && windowOnScreen && selected == conversation
    }
}
