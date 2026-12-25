//
//  IDProtocol.h
//  iDisplayReceiver
//
//  IDP/1 协议常量与帧头定义（小端序），与 Windows 端 PROTOCOL.md 一致。
//

#import <Foundation/Foundation.h>

/// 帧头固定 24 字节
#define ID_FRAME_HEADER_SIZE 24
#define ID_MAGIC 0x31464449
#define ID_PROTOCOL_VERSION 1

#define ID_UDP_PORT 8899
#define ID_TCP_PORT 8900

typedef NS_ENUM(uint8_t, IDFrameType) {
    IDFrameTypeH264    = 0x01,
    IDFrameTypeMjpeg   = 0x02,
    IDFrameTypeAudio   = 0x03, // PCM 16bit 音频帧（可选）
    IDFrameTypeControl = 0x10
};

typedef NS_ENUM(uint8_t, IDFrameFlag) {
    IDFrameFlagKeyframe = 0x01,
    IDFrameFlagUrgent   = 0x02
};

/// 帧头结构（主机序字段；解析时按小端转换）
typedef struct {
    uint32_t magic;
    uint8_t  version;
    uint8_t  type;
    uint8_t  flags;
    uint8_t  reserved;
    int64_t  timestamp;
    uint32_t frameId;
    uint32_t payloadLen;
} IDFrameHeader;

/// 小端读写辅助
uint32_t IDReadLE32(const uint8_t *p);
int64_t  IDReadLE64(const uint8_t *p);

/// 解析帧头：成功返回 YES，header 与 consumed 字节数输出
BOOL IDParseFrameHeader(const uint8_t *buf, NSUInteger len, IDFrameHeader *header);

@interface IDProtocol : NSObject

/// 构造 hello 控制消息 JSON 数据
+ (NSData *)helloWithDeviceName:(NSString *)name
                             os:(NSString *)os
                        screenW:(NSInteger)w
                        screenH:(NSInteger)h;

/// 构造 hello（含连接方式 wired / wireless，供 Windows 端区分 USB 有线自动识别）
+ (NSData *)helloWithDeviceName:(NSString *)name
                             os:(NSString *)os
                        screenW:(NSInteger)w
                        screenH:(NSInteger)h
                      transport:(NSString *)transport;

/// 构造 hello（附带接收端画质档位 0..5 与帧率 0/15/20/24/30/60，双端设置同步）
+ (NSData *)helloWithDeviceName:(NSString *)name
                             os:(NSString *)os
                        screenW:(NSInteger)w
                        screenH:(NSInteger)h
                      transport:(NSString *)transport
                        quality:(NSInteger)quality
                            fps:(NSInteger)fps;

/// 解析控制消息 JSON 为字典
+ (NSDictionary *)parseControl:(NSData *)data;

/// 构造控制消息帧（帧头+JSON负载）
+ (NSData *)frameWithControl:(NSDictionary *)dict frameId:(uint32_t)fid;

+ (int64_t)nowMs;

@end
