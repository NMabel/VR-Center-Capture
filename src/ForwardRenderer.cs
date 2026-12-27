using System;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;

namespace VRMirrorTools
{
    public partial class Renderer
    {
        sealed class Plane : IDisposable
        {
            public ShaderResourceView Read;
            public UnorderedAccessView Write;
            public Plane(SharpDX.Direct3D11.Device device,int w,int h)
            {
                using var tex=new Texture2D(device,new Texture2DDescription {
                    Width=w,Height=h,MipLevels=1,ArraySize=1,Format=Format.R32_UInt,
                    SampleDescription=new SampleDescription(1,0),
                    BindFlags=BindFlags.ShaderResource|BindFlags.UnorderedAccess});
                Read=new ShaderResourceView(device,tex);
                try {Write=new UnorderedAccessView(device,tex);}
                catch {Read.Dispose();throw;}
            }
            public void Dispose(){Read.Dispose();Write.Dispose();}
        }
        Plane z0,z1,tiles;
        int fw,fh;
        ComputeShader project,match;
        PixelShader resolve;
        internal string ForwardError {get;private set;}
        void DropForward() {
            z0?.Dispose();z1?.Dispose();tiles?.Dispose();
            z0=z1=tiles=null;
        }
        void DrawForward(DrawParams d,bool swapped)
        {
            if(fw!=_w || fh!=_h)DropForward();
            if(z0==null) {
                if((long)_w*_h*8>96L*1024*1024)throw new InvalidOperationException("Forward buffers exceed 96 MiB");
                fw=_w;fh=_h;
                z0=new Plane(_dev,fw,fh);z1=new Plane(_dev,fw,fh);
            }
            int nx=(fw+31)/32,ny=(fh+31)/32;
            bool hud=d.S.XrAutoHud && !d.S.XrHud && !d.DebugDepth && !d.DebugWarpMask && !d.XrWireframe;
            byte[] Shader(string entry,string target) {
                using var code=SharpDX.D3DCompiler.ShaderBytecode.Compile("#define OPENXR_METRES 1\n"+Hlsl+ForwardCode,entry,target);
                return code.Bytecode.Data;
            }
            project??=new ComputeShader(_dev,Shader("Project","cs_5_0"));
            resolve??=new PixelShader(_dev,Shader("ResolveForward","ps_5_0"));
            if(hud) {
                match??=new ComputeShader(_dev,Shader("MatchHud","cs_5_0"));
                tiles??=new Plane(_dev,nx,ny);
            }
            var cs=_ctx.ComputeShader;var ps=_ctx.PixelShader;
            try {
                _ctx.ClearUnorderedAccessView(z0.Write,new Int4(0));
                _ctx.ClearUnorderedAccessView(z1.Write,new Int4(0));
                cs.SetConstantBuffer(0,_cb);
                cs.SetSampler(0,_samp);
                cs.SetShaderResource(0,swapped?d.SrvR:d.SrvL);
                cs.SetShaderResource(1,swapped?d.SrvL:d.SrvR);
                cs.SetUnorderedAccessView(0,z0.Write);
                cs.SetUnorderedAccessView(1,z1.Write);
                cs.Set(project);
                _ctx.Dispatch((d.SrcWidth+7)/8,(d.SrcHeight+7)/8,2);
                cs.SetUnorderedAccessView(0,null);
                cs.SetUnorderedAccessView(1,null);
                if(hud) {
                    cs.SetUnorderedAccessView(2,tiles.Write);
                    cs.Set(match);
                    _ctx.Dispatch(nx,ny,1);
                    cs.SetUnorderedAccessView(2,null);
                }
                ps.SetShaderResource(4,z0.Read);
                ps.SetShaderResource(5,z1.Read);
                if(hud)ps.SetShaderResource(6,tiles.Read);
                Fullscreen(resolve,_rtv,fw,fh);
            } finally {
                for(int i=0;i<3;i++) {cs.SetUnorderedAccessView(i,null);ps.SetShaderResource(4+i,null);}
                cs.SetShaderResource(0,null);cs.SetShaderResource(1,null);cs.Set(null);
            }
        }

        const string ForwardCode=@"
RWTexture2D<uint> zLeft : register(u0);
RWTexture2D<uint> zRight : register(u1);
RWTexture2D<uint> motion : register(u2);
Texture2D<uint> zl : register(t4);
Texture2D<uint> zr : register(t5);
Texture2D<uint> shifts : register(t6);

// Positive reciprocal depth has unsigned ordering. Each eye resolves
// independently so an occluded eye cannot overwrite the other eye's color.
[numthreads(8,8,1)]
void Project(uint3 id:SV_DispatchThreadID) {
    if(any(id.xy>=Warp0.xy))return;
    bool right=id.z!=0;
    float z=right?texR.Load(int3(id.xy,0)).a:texL.Load(int3(id.xy,0)).a;
    if(!(z>0) || !isfinite(z))return;
    // A quantized visibility contour can leave near-plane clear pixels just
    // inside the valid border. Their parallax can reach the center of the image.
    float baseline=length(float3(WarpL0.w-WarpR0.w,WarpL1.w-WarpR1.w,WarpL2.w-WarpR2.w));
    [branch] if(z<2*baseline) {
        int2 span=max(int2(2,2),int2(ceil(Warp0.xy/160)));
        [unroll] for(int k=0;k<4;k++){
            int2 neighbor=int2(id.xy)+span*int2(k&1?1:-1,k&2?1:-1);
            float neighborDepth=right?texR.Load(int3(neighbor,0)).a:texL.Load(int3(neighbor,0)).a;
            if(neighborDepth<0)return;
        }
    }
    float4 intr=right?IntrR:IntrL;
    float2 uv=(id.xy+0.5)/Warp0.xy;
    float3 p=z*float3(lerp(intr.x,intr.y,uv.x),lerp(intr.z,-intr.w,uv.y),-1);
    float3 q=right?mulAffine(WarpR0,WarpR1,WarpR2,p):mulAffine(WarpL0,WarpL1,WarpL2,p);
    if(q.z>=-0.001)return;
    float2 px=(0.5+float2(0.5,-0.5)*q.xy/(-q.z*View.xy))*Warp0.zw;
    if(any(px< -1) || any(px>Warp0.zw+1))return;
    uint key=asuint(-1/q.z);
    // Pixel footprint in spectator space. Clamp expansion to two per axis
    // so adjacent foreground samples can't span a large disocclusion.
    float2 footprint=float2(intr.y-intr.x,intr.z+intr.w)*Warp0.zw/(2*View.xy*Warp0.xy)*z/(-q.z);
    float2 radius=clamp(footprint*0.53,0.5,1.0);
    int2 origin=int2(floor(px-0.5));
    [unroll] for(int j=0;j<4;j++) {
        int2 at=origin+int2(j&1,j>>1);
        if(any(at<0)||any(at>=Warp0.zw)||any(abs(at+0.5-px)>radius))continue;
        if(right)InterlockedMax(zRight[at],key);
        else InterlockedMax(zLeft[at],key);
    }
}
float2 projectUv(bool right,float3 ray,float invZ) {
    float4 a=right?WarpR0:WarpL0,b=right?WarpR1:WarpL1,c=right?WarpR2:WarpL2;
    float4 intr=right?IntrR:IntrL;
    float3 v=mulAffineT(a,b,c,ray-float3(a.w,b.w,c.w)*invZ);
    float2 t=v.xy/max(-v.z,1e-6);
    return float2((t.x-intr.x)/(intr.y-intr.x),(intr.z-t.y)/(intr.z+intr.w));
}
float3 rayFor(float2 px) {
    return float3((px/Warp0.zw-0.5)*float2(2,-2)*View.xy,-1);
}
float4 fetchEye(bool right,float2 uv) {
    return right?texR.SampleLevel(samp,uv,0):texL.SampleLevel(samp,uv,0);
}
float3 surface(bool right,float3 ray,float invZ) {
    float2 uv=projectUv(right,ray,invZ);
    float4 a=right?WarpR0:WarpL0,b=right?WarpR1:WarpL1,c=right?WarpR2:WarpL2;
    float d=-mulAffineT(a,b,c,ray/invZ-float3(a.w,b.w,c.w)).z;
    float4 sample0=fetchEye(right,uv);
    if(abs(sample0.a-d)<0.025*d)return sample0.rgb;
    float2 pos=uv*Warp0.xy-0.5;
    int2 low=int2(floor(pos));
    float best=1e30;
    float3 rgb=sample0.rgb;
    [unroll] for(int i=0;i<4;i++) {
        int2 p=low+int2(i&1,i>>1);
        float4 v=right?texR.Load(int3(p,0)):texL.Load(int3(p,0));
        float cost=abs(v.a-d)/max(d,0.001)+0.015*dot(pos-p,pos-p);
        if(v.a>0 && cost<best){best=cost;rgb=v.rgb;}
    }
    return rgb;
}

// Compare high-contrast patches at infinity in rectified spectator coordinates.
// Only consider large positive stereo disparities with far depth behind them.
groupshared float errors[64];
groupshared float contrast[64];
[numthreads(64,1,1)]
void MatchHud(uint3 group:SV_GroupID,uint lane:SV_GroupIndex) {
    float stepPx=max(1,round(Warp0.z/640));
    float dx=lane*stepPx*(Mix.x>0.5?-1:1);
    float cost=0,signal=0,n=0,total=0,farCount=0;
    [unroll] for(int k=0;k<16;k++) {
        float2 xy=group.xy*32+float2(k%4,k/4)*8+4;
        float2 u=projectUv(true,rayFor(xy),0);
        // Follow the physical eye baseline, including roll stabilization.
        float3 delta=float3(WarpR0.x,WarpR1.x,WarpR2.x)*(dx*2*View.x/Warp0.z);
        float2 v=projectUv(false,rayFor(xy)+delta,0);
        float4 a=fetchEye(true,u),b=fetchEye(false,v);
        float l=dot(saturate(a.rgb),float3(.25,.6,.15));
        float m=dot(saturate(b.rgb),float3(.25,.6,.15));
        if(a.a>10 && all(u>0) && all(u<1)) {
            n++;
            signal+=l*l;total+=l;farCount+=b.a>10?1:0;
            cost+=b.a>0 && all(v>0) && all(v<1)?abs(l-m):1;
        }
    }
    errors[lane]=n>=11 && (lane==0 || farCount>=n*0.75)?cost/n:1;
    contrast[lane]=signal/max(n,1)-pow(total/max(n,1),2);
    GroupMemoryBarrierWithGroupSync();
    if(lane==0) {
        float best=errors[0]*0.53; uint choice=0;
        for(uint i=4;i<64;i++) if(errors[i]<best){best=errors[i];choice=i;}
        motion[group.xy]=errors[0]>0.07 && contrast[0]>0.010 && best<0.095?choice:0;
    }
}
float hudWeight(float2 px) {
    int2 tile=int2(px/32);
    // Require adjacent high-contrast tiles in the same row to agree.
    // Feather along the text line, keeping the patch narrow vertically.
    float weight=0;
    [unroll] for(int j=-1;j<=1;j++) {
        uint prev=0;
        [unroll] for(int k=-4;k<=4;k++) {
            int2 t=tile+int2(k,j);
            uint shift=shifts.Load(int3(t,0));
            if(prev && shift && abs(float(shift)-prev)<=2) {
                float2 dist=abs(px-(t*32+float2(0,16)));
                float2 w=1-smoothstep(float2(94,18),float2(124,32),dist);
                weight=max(weight,w.x*w.y);
            }
            prev=shift;
        }
    }
    return weight;
}
float4 ResolveForward(VSOut i):SV_Target {
    float2 px=i.pos.xy;
    if(insideMask(float2(i.uv.x*2-1,1-i.uv.y*2))<0.5)return float4(0,0,0,1);
    int2 at=int2(px);
    float l=asfloat(zl.Load(int3(at,0))),r=asfloat(zr.Load(int3(at,0)));
    if(Warp2.w>0.5)return float4(r>0,l>0,0,1);
    float invZ=max(l,r);
    float3 ray=rayFor(px);
    if(Warp2.z>0.5) {
        if(invZ==0)return float4(1,0,1,1);
        float grey=saturate(1-log10(max(0.1,1/invZ)*10)/3);
        return float4(grey,grey,grey,1);
    }
    bool right=r>0 && r*1.025>=l;
    float3 rgb=0;
    if(invZ>0) {
        rgb=surface(right,ray,right?r:l);
        // Blend only the far background at the preferred eye's periphery.
        // Large color differences could be UI or a reflection.
        if(l>0 && r>0 && invZ<0.05 && abs(l-r)<invZ*0.02) {
            float2 u=projectUv(true,ray,r);
            float edge=min(min(u.x,u.y),min(1-u.x,1-u.y));
            // Look ahead toward the outside of the optical mask.
            float2 outward=u-0.5;
            float hidden=0;
            [unroll] for(int k=1;k<=5;k++) {
                float2 probe=u+outward*(0.03*k);
                hidden+=any(probe<0)||any(probe>=1)||fetchEye(true,probe).a<0?0.2:0;
            }
            edge=min(edge,0.12-0.105*hidden);
            float3 alt=surface(false,ray,l);
            float w=(1-smoothstep(.015,.12,edge))*(1-smoothstep(.08,.35,length(alt-rgb)));
            rgb=lerp(rgb,alt,w);
        }
    } else {
        // Bounded repair in the output depth buffer, only between valid hits.
        [loop] for(int j=0;j<6;j++) {
            int2 shift=(j%2?int2(0,1):int2(1,0))*(j/2+1);
            int3 a=int3(at-shift,0),b=int3(at+shift,0);
            float2 u=asfloat(uint2(zl.Load(a),zr.Load(a))),v=asfloat(uint2(zl.Load(b),zr.Load(b)));
            float x=max(u.x,u.y),y=max(v.x,v.y);
            if(x>0 && y>0) {
                rgb=x<y?surface(u.y>=u.x,rayFor(px-shift),x):surface(v.y>=v.x,rayFor(px+shift),y);
                break;
            }
        }
    }
    float weight=0;
    if(Flags.y>0) {
        float2 p=abs(i.uv-float2(0.5,Flags.z))*2/Flags.y;
        weight=1-smoothstep(0.8,1,max(p.x,p.y));
    } else if(Mix.y>0.5)weight=hudWeight(px);
    if(Mix.z>0.5)return float4(weight,shifts.Load(int3(at/32,0))/63.0,0,1);
    if(weight>0) {
        float2 uv=projectUv(true,ray,0);
        float4 hud=fetchEye(true,uv);
        if(hud.a>0 && all(uv>0) && all(uv<1))rgb=lerp(rgb,hud.rgb,weight);
    }
    return float4(encodeSrgb(rgb),1);
}
";
    }
}
