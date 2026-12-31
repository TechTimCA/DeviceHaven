#import "Screen.h"
#include <pthread.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>

static int s_socket = -1;
static pthread_mutex_t s_write = PTHREAD_MUTEX_INITIALIZER;
static const int32_t MaxFrame = 16 * 1024 * 1024;

BOOL DHConnect(void) {
    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0) return NO;
    int on = 1, big = 1 << 20;
    setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &on, sizeof on);
    setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &big, sizeof big);
    struct sockaddr_un address = { .sun_family = AF_UNIX };
    strlcpy(address.sun_path, DH_SOCKET, sizeof address.sun_path);
    uid_t uid = (uid_t)-1;
    gid_t gid;
    // Only the agent (root) may tell this app what to do.
    if (connect(fd, (struct sockaddr *)&address, sizeof address) != 0 || getpeereid(fd, &uid, &gid) != 0 || uid != 0) {
        close(fd);
        return NO;
    }
    s_socket = fd;
    return YES;
}

static BOOL ReadAll(void *buffer, size_t length) {
    uint8_t *p = buffer;
    while (length > 0) {
        ssize_t n = read(s_socket, p, length);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return NO;
        p += n;
        length -= (size_t)n;
    }
    return YES;
}

static BOOL WriteAll(const void *buffer, size_t length) {
    const uint8_t *p = buffer;
    while (length > 0) {
        ssize_t n = write(s_socket, p, length);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return NO;
        p += n;
        length -= (size_t)n;
    }
    return YES;
}

BOOL DHReadFrame(uint8_t *kind, NSData **data) {
    uint8_t header[5];
    if (!ReadAll(header, sizeof header)) return NO;
    int32_t length;
    memcpy(&length, header + 1, 4);
    if (length < 0 || length > MaxFrame || (header[0] != DHBinary && header[0] != DHText)) return NO;
    NSMutableData *bytes = [NSMutableData dataWithLength:(NSUInteger)length];
    if (length > 0 && !ReadAll(bytes.mutableBytes, (size_t)length)) return NO;
    *kind = header[0];
    *data = bytes;
    return YES;
}

static void Send(uint8_t kind, NSData *data) {
    if (data.length > (NSUInteger)MaxFrame) return;
    uint8_t header[5] = { kind };
    int32_t length = (int32_t)data.length;
    memcpy(header + 1, &length, 4);
    pthread_mutex_lock(&s_write);
    BOOL ok = s_socket >= 0 && WriteAll(header, sizeof header) && WriteAll(data.bytes, data.length);
    pthread_mutex_unlock(&s_write);
    if (!ok) DHFinish();
}

void DHSendData(NSData *data) { Send(DHBinary, data); }

void DHSendJson(NSDictionary *message) {
    NSData *json = [NSJSONSerialization dataWithJSONObject:message options:0 error:nil];
    if (json) Send(DHText, json);
}

void DHDisconnect(void) {
    if (s_socket >= 0) shutdown(s_socket, SHUT_RDWR);
}
