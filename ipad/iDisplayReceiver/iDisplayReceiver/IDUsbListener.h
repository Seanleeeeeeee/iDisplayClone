//
//  IDUsbListener.h
//  有线 USB 直连监听：等待 Windows 通过 Apple usbmux 转发到本地端口的连接
//

#import <Foundation/Foundation.h>

@protocol IDUsbListenerDelegate <NSObject>
- (void)usbListenerDidAcceptSocket:(int)fd;
@end

@interface IDUsbListener : NSObject

@property (nonatomic, weak) id<IDUsbListenerDelegate> delegate;
@property (nonatomic, readonly) BOOL running;
@property (nonatomic, readonly) int port;

- (BOOL)startOnPort:(int)port;
- (void)stop;

@end
