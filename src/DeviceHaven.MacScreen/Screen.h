// DeviceHaven Remote Screen: the Mac's side of a remote screen session.
//
// The agent runs as root without a screen of its own, so macOS starts this small app in the session of the person
// who's signed in, only while somebody is connecting. It asks them, captures the screen, and moves the mouse and
// keyboard. It talks only to the agent, over a socket in /var/run that only the agent can make.
//
// macOS ties "Screen Recording" and "Accessibility" to this exact program. The agent therefore never replaces it
// unless CFBundleVersion in Info.plist went up, and then the person has to allow it again. So: keep what can live in
// the agent out of here, and when a change is needed, raise the version (a test checks that).
#import <AppKit/AppKit.h>

#define DH_SOCKET "/var/run/com.devicehaven.screen.sock"
#define DH_NAME @"DeviceHaven Remote Screen"

// ---- Connection.m: frames to and from the agent, [kind:u8][length:i32 LE][bytes], as RemoteProtocol in the agent ----
enum { DHBinary = 1, DHText = 2 };
BOOL DHConnect(void);
BOOL DHReadFrame(uint8_t *kind, NSData **data);
void DHSendData(NSData *data);
void DHSendJson(NSDictionary *message);
void DHDisconnect(void);

// ---- Capture.m ----
void DHCaptureStart(BOOL viewOnly);
void DHCaptureCaps(int version);
void DHCaptureAck(void);
void DHCaptureMonitor(NSInteger index);
void DHCaptureDisplaysChanged(void);
/// A place in the picture as a place on the desktop. NO before the first picture.
BOOL DHCaptureToDesktop(double x, double y, CGPoint *point);

// ---- Input.m ----
void DHInputMessage(NSString *kind, NSDictionary *message);
void DHInputReleaseAll(void);
void DHFilesMessage(NSString *kind, NSDictionary *message);
void DHFilesAbandon(void);

// ---- Interface.m (main thread) ----
void DHAskPerson(NSString *admin, BOOL viewOnly, void (^answered)(BOOL allow));
void DHShowGuide(NSString *admin);
void DHShowBanner(NSString *admin, BOOL viewOnly);
void DHShowChat(NSString *admin, NSString *text);
BOOL DHGuideShowing(void);

// ---- main.m ----
/// Tells the agent what macOS allows right now.
void DHSendState(BOOL screen, BOOL control);
/// The session is over: lets go of any keys, closes the connection and quits (unless the permission window is open).
void DHFinish(void);

static inline NSString *DHString(id value, NSUInteger max) {
    if (![value isKindOfClass:NSString.class]) return @"";
    NSString *s = value;
    return s.length > max ? [s substringToIndex:max] : s;
}
static inline double DHNumber(id value) { return [value isKindOfClass:NSNumber.class] ? [value doubleValue] : 0; }
static inline BOOL DHBool(id value) { return [value isKindOfClass:NSNumber.class] && [value boolValue]; }
