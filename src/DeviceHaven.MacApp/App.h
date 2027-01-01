// The DeviceHaven app on a Mac: a menu bar icon, notices, and a window with the same pages as the Windows app.
// It runs as the person who's signed in and can't change anything itself. Everything it shows comes from the DeviceHaven
// agent over a socket on this Mac, and the agent decides what it may ask for (AppRequests.cs, MacAppServer.cs).
#import <AppKit/AppKit.h>

#define DH_SOCKET "/var/run/com.devicehaven.agent.sock"

/// Asks the agent on a background thread, one question at a time, and answers on the main thread. Nil: it isn't running.
void DHAsk(NSDictionary *request, void (^done)(NSDictionary *reply));

/// Who's signed in, memory, battery, uptime and disks, read now.
NSDictionary *DHLive(void);

/// A notice in the corner of the screen. macOS's own notifications aren't there for an app without a paid Apple
/// certificate. `stays`: until it's closed. `click` runs when it's clicked.
void DHNotice(NSString *title, NSString *text, BOOL stays, void (^click)(void));

/// The agent's times, which are more precise than NSISO8601DateFormatter reads.
NSDate *DHDate(id text);

/// The value if it's of that kind, otherwise nil: JSON's null is an object too.
#define DHIs(type, value) ({ id dh_value = (value); [dh_value isKindOfClass:[type class]] ? (type *)dh_value : nil; })
