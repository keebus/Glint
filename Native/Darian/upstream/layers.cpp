#include "fast.h"

#ifndef DARIAN_COMPACT
using Weight=float;
#endif

extern "C" float expf(float);

template<class S> static float dot(const float* x,const S* y,int n) {
    float v=0;
    for(int i=0;i<n;i++) v+=x[i]*y[i];
    return v;
}

template<class S> static void affine(const float* x,const S* p,float* y,int a,int b) {
    const S* bias=p+a*b;
    for(int j=0;j<b;j++) y[j]=bias[j]+dot(x,p+j*a,a);
}

template<class S> void norm(const float* x,const S* p,float* y,int n,int c) {
    for(int t=0;t<n;t++,x+=c,y+=c) {
        float avg=0,var=0;
        for(int j=0;j<c;j++) avg+=x[j];
        avg/=c;
        for(int j=0;j<c;j++) var+=(x[j]-avg)*(x[j]-avg);
        float r=1/__builtin_sqrtf(var/c+1e-5f);
        for(int j=0;j<c;j++) y[j]=p[j+c]+(x[j]-avg)*r*p[j];
    }
}

extern "C" void norm(const float* x,const float* p,float* y,int n,int c) {
    norm<float>(x,p,y,n,c);
}

#ifdef DARIAN_DEVICE
constexpr int lanes=larger(larger(C,G),V);
constexpr int inputs=larger(larger(lanes,D),85);
#else
constexpr int lanes=256,inputs=256;
#endif
using Row=float __attribute__((vector_size(4*tile)));

template<class S> static void batch(const Row* x,const S* p,Row* y,int a,int b,const S* bias=nullptr) {
    if(!bias)bias=p+a*b;
    for(int j=0;j+4<=b;j+=4) {
#if defined(__ARM_FEATURE_FMA) && defined(__thumb2__) && __ARM_ARCH_PROFILE == 'M'
        const Row* q=x;
        Row* row=y+j;
        for(int i=0;i<4;i++)row[i]=Row{}+float(bias[j+i]);
        const S *w0=p+j*a,*w1=w0+a,*w2=w1+a,*w3=w2+a;
        int n=a,word;
        asm volatile(
            "vldmia %[out],{s0-s15}\n"
            "1: vldmia %[x]!,{s16-s19}\n"
            ".if %c[bytes]==2\n"
            "ldrh %[word],[%[a]],#2\nvmov s20,%[word]\nvcvtb.f32.f16 s20,s20\n"
            "ldrh %[word],[%[b]],#2\nvmov s21,%[word]\nvcvtb.f32.f16 s21,s21\n"
            "ldrh %[word],[%[c]],#2\nvmov s22,%[word]\nvcvtb.f32.f16 s22,s22\n"
            "ldrh %[word],[%[d]],#2\nvmov s23,%[word]\nvcvtb.f32.f16 s23,s23\n"
            ".else\n"
            "vldmia %[a]!,{s20}\n"
            "vldmia %[b]!,{s21}\n"
            "vldmia %[c]!,{s22}\n"
            "vldmia %[d]!,{s23}\n"
            ".endif\n"
            "vfma.f32 s0,s16,s20\nvfma.f32 s1,s17,s20\n"
            "vfma.f32 s2,s18,s20\nvfma.f32 s3,s19,s20\n"
            "vfma.f32 s4,s16,s21\nvfma.f32 s5,s17,s21\n"
            "vfma.f32 s6,s18,s21\nvfma.f32 s7,s19,s21\n"
            "vfma.f32 s8,s16,s22\nvfma.f32 s9,s17,s22\n"
            "vfma.f32 s10,s18,s22\nvfma.f32 s11,s19,s22\n"
            "vfma.f32 s12,s16,s23\nvfma.f32 s13,s17,s23\n"
            "vfma.f32 s14,s18,s23\nvfma.f32 s15,s19,s23\n"
            "subs %[k],#1\n"
            "bne 1b\n"
            "vstmia %[out],{s0-s15}\n"
            :[word]"=&r"(word),[x]"+&r"(q),[a]"+&r"(w0),[b]"+&r"(w1),[c]"+&r"(w2),[d]"+&r"(w3),[k]"+&r"(n)
            :[out]"r"(row),[bytes]"i"(sizeof(S))
            :"memory","cc","d0","d1","d2","d3","d4","d5","d6","d7","d8","d9","d10","d11");
#else
        Row sums[4];
        for(int i=0;i<4;i++) sums[i]=Row{}+float(bias[j+i]);
        for(int k=0;k<a;k++)
            for(int i=0;i<4;i++) sums[i]+=x[k]*float(p[(j+i)*a+k]);
        for(int i=0;i<4;i++) y[j+i]=sums[i];
#endif
    }
    for(int j=b-b%4;j<b;j++) {
        Row s=Row{}+float(bias[j]);
        for(int k=0;k<a;k++) s+=x[k]*float(p[j*a+k]);
        y[j]=s;
    }
}

template<class S> void project(const float* x,const S* p,float* y,int n,int a,int b) {
#if defined(__ARM_ARCH_PROFILE) && __ARM_ARCH_PROFILE == 'M'
    constexpr int step=16;
#else
    constexpr int step=768;
#endif
    Row in[inputs],out[step];
    int t=0;
    if(a<=inputs && b<=768) for(;t+tile<=n;t+=tile) {
        for(int j=0;j<a;j++) for(int r=0;r<tile;r++) in[j][r]=x[(t+r)*a+j];
        for(int k=0;k<b;k+=step){
            int d=b-k<step?b-k:step;
            batch(in,p+k*a,out,a,d,p+a*b+k);
            for(int r=0;r<tile;r++) for(int j=0;j<d;j++) y[(t+r)*b+k+j]=out[j][r];
        }
    }
    for(;t<n;t++) affine(x+t*a,p,y+t*b,a,b);
}

extern "C" void project(const float* x,const float* p,float* y,int n,int a,int b) {
    project<float>(x,p,y,n,a,b);
}

static void mix_rows(float* x,const Weight* p,float* z,int n,int c,int dilation,const float* up,int begin,int end) {
    if(c>lanes) __builtin_trap();
    norm(x,p,z,n,c);
    const Weight* local=p+2*c;
    const float* down=up+2*c*(c+1);
    Row in[lanes],h[2*lanes];
    float work[tile][lanes];
    for(int t=begin;t<end;t+=tile) {
        int d=end-t<tile?end-t:tile;
        for(int r=0;r<d;r++) {
            for(int j=0;j<c;j++) work[r][j]=z[(t+r)*c+j]+local[5*c+j];
            for(int i=0;i<5;i++) {
                int k=t+r+(i-2)*dilation;
                if(k>=0 && k<n)
                    for(int j=0;j<c;j++) work[r][j]+=local[5*j+i]*z[k*c+j];
            }
        }
        for(int r=d;r<tile;r++) for(int j=0;j<c;j++) work[r][j]=0;
        for(int j=0;j<c;j++) for(int r=0;r<tile;r++) in[j][r]=work[r][j];
        batch(in,up,h,c,2*c);
        for(int j=0;j<2*c;j++) for(int r=0;r<tile;r++) h[j][r]/=1+exponential(-h[j][r]);
        batch(h,down,in,2*c,c);
        for(int r=0;r<d;r++) for(int j=0;j<c;j++) x[(t+r)*c+j]+=in[j][r];
    }
}

extern "C" void mix(float* x,const Weight* p,float* z,int n,int c,int dilation,const float* up) {
    mix_rows(x,p,z,n,c,dilation,up,0,n);
}

extern "C" void attend(float* x,const Weight* p,float* z,int n,int c,const float* proj) {
    if(c>lanes || c%4 || n>640) __builtin_trap();
    const int w=c/4;
    const float scales[]={.015f,.06f,.18f,.45f};
    const float r=1/__builtin_sqrtf(w);
    float* qkv=z+n*c;
    norm(x,p,z,n,c);
    project(z,proj,qkv,n,c,3*c);
    float a[640],v[lanes];
    for(int i=0;i<n;i++) {
        for(int head=0;head<4;head++) {
            float m=-1e30f,sum=0;
            const float* q=qkv+head*w;
            for(int j=0;j<n;j++) {
                a[j]=dot(q+3*c*i,q+(3*j+1)*c,w)*r-scales[head]*(j>i?j-i:i-j);
                if(a[j]>m) m=a[j];
            }
            for(int k=0;k<w;k++) v[k+head*w]=0;
            for(int j=0;j<n;j++) {
                float s=expf(a[j]-m);
                sum+=s;
                for(int k=0;k<w;k++) v[k+head*w]+=s*q[(3*j+2)*c+k];
            }
            for(int k=0;k<w;k++) v[k+head*w]/=sum;
        }
        affine(v,proj+3*c*(c+1),z,c,c);
        for(int k=0;k<c;k++) x[i*c+k]+=z[k];
    }
}
