// Convert both projection subimages to linear RGB and positive eye-space metres.
// Depth endpoints can be reversed or infinite. The desktop has no dependency
// on the runtime's native depth format, MSAA layout or depth range.
cbuffer View : register(b0) {
    uint4 rect;
    uint4 depthRect;
    uint4 outputInfo; // width, height, eye, depth sample count (0 if absent)
    float4 planes;    // minDepth, maxDepth, reciprocal nearZ, reciprocal farZ
};
Texture2DArray<float4> colorImage : register(t0);
Texture2DArray<float> depthImage : register(t1);
Texture2DMSArray<float> multiDepth : register(t2);
RWTexture2D<float4> stereo : register(u0);
float meters(float z) {
    float t = saturate((z-planes.x)/(planes.y-planes.x));
    return rcp(max(1.0/60000.0,lerp(planes.z,planes.w,t)));
}
[numthreads(8,8,1)]
void main(uint3 id: SV_DispatchThreadID) {
    if (any(id.xy >= outputInfo.xy)) return;
    float2 uv = (float2(id.xy)+0.5)/float2(outputInfo.xy);
    uint2 c = rect.xy + min(uint2(uv*rect.zw),rect.zw-1);
    float3 rgb = colorImage.Load(int4(c,0,0)).rgb;
    float d = 0;
    if (outputInfo.w) {
        uint2 p = depthRect.xy + min(uint2(uv*depthRect.zw),depthRect.zw-1);
        if (outputInfo.w == 1) d = meters(depthImage.Load(int4(p,0,0)));
        else {
            d = 60000;
            for (uint i=0;i<outputInfo.w;i++) d = min(d,meters(multiDepth.Load(int3(p,0),i)));
        }
    }
    stereo[uint2(id.x+outputInfo.z*outputInfo.x,id.y)] = float4(rgb,d);
}
