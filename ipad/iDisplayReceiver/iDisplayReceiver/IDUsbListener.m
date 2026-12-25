//
//  IDUsbListener.m
//

#import "IDUsbListener.h"
#import <sys/socket.h>
#import <netinet/in.h>
#import <netinet/tcp.h>
#import <unistd.h>
#import <errno.h>
#import <string.h>
#import <sys/select.h>

@interface IDUsbListener () {
    int _listenFd;
    BOOL _running;
    int _port;
}
@end

@implementation IDUsbListener

- (instancetype)init {
    self = [super init];
    if (self) {
        _listenFd = -1;
        _running = NO;
        _port = 0;
    }
    return self;
}

- (BOOL)running { return _running; }
- (int)port { return _port; }

- (BOOL)startOnPort:(int)port {
    if (_running) return YES;
    if (port <= 0 || port > 65535) return NO;

    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return NO;
    int reuse = 1;
    setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &reuse, sizeof(reuse));

    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    addr.sin_addr.s_addr = htonl(INADDR_ANY);
    if (bind(fd, (struct sockaddr *)&addr, sizeof(addr)) < 0 || listen(fd, 4) < 0) {
        close(fd);
        return NO;
    }
    _listenFd = fd;
    _port = port;
    _running = YES;
    [self performSelectorInBackground:@selector(acceptLoop) withObject:nil];
    return YES;
}

- (void)stop {
    _running = NO;
    if (_listenFd >= 0) {
        shutdown(_listenFd, SHUT_RDWR);
        close(_listenFd);
        _listenFd = -1;
    }
}

- (void)acceptLoop {
    @autoreleasepool {
        while (_running) {
            fd_set rset;
            FD_ZERO(&rset);
            int lfd = _listenFd;
            if (lfd < 0) break;
            FD_SET(lfd, &rset);
            struct timeval tv;
            tv.tv_sec = 0;
            tv.tv_usec = 400000;
            int rc = select(lfd + 1, &rset, NULL, NULL, &tv);
            if (rc < 0) {
                if (errno == EINTR) continue;
                break;
            }
            if (rc == 0 || !FD_ISSET(lfd, &rset)) continue;

            int cfd = accept(lfd, NULL, NULL);
            if (cfd < 0) continue;
            int nodelay = 1;
            setsockopt(cfd, IPPROTO_TCP, TCP_NODELAY, &nodelay, sizeof(nodelay));
            struct timeval rtv;
            rtv.tv_sec = 0;
            rtv.tv_usec = 500000;
            setsockopt(cfd, SOL_SOCKET, SO_RCVTIMEO, &rtv, sizeof(rtv));

            if (!_running) { close(cfd); break; }
            int accepted = cfd;
            dispatch_async(dispatch_get_main_queue(), ^{
                if ([self.delegate respondsToSelector:@selector(usbListener:didAcceptSocket:)])
                    [self.delegate usbListener:self didAcceptSocket:accepted];
                else
                    close(accepted);
            });
        }
    }
}

- (void)dealloc {
    [self stop];
}

@end
