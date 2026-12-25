//
//  IDUsbListener.h
//  TCP 接入监听：8901 接收 Windows usbmux 有线通道，8900 接收 Windows 点击设备主动发起的无线连接
//

#import <Foundation/Foundation.h>

@class IDUsbListener;

@protocol IDUsbListenerDelegate <NSObject>
- (void)usbListener:(IDUsbListener *)listener didAcceptSocket:(int)fd;
@end

@interface IDUsbListener : NSObject

@property (nonatomic, weak) id<IDUsbListenerDelegate> delegate;
@property (nonatomic, readonly) BOOL running;
@property (nonatomic, readonly) int port;
@property (nonatomic, assign) int tag; // 业务标记，便于区分有线/无线监听

- (BOOL)startOnPort:(int)port;
- (void)stop;

@end
