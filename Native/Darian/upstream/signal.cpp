#include <stdint.h>
#include "fast.h"

extern "C" {
    float expf(float);
    float sinf(float);
    float cosf(float);
}

namespace {
constexpr int N=512, H=256;
constexpr float pi=3.14159265358979323846f;

struct Bin {
    float a,b;
    Bin operator+(Bin z) const { return {a+z.a,b+z.b}; }
    Bin operator-(Bin z) const { return {a-z.a,b-z.b}; }
    Bin operator*(Bin z) const { return {a*z.a-b*z.b,a*z.b+b*z.a}; }
    Bin operator*(float x) const { return {a*x,b*x}; }
    Bin conj() const { return {a,-b}; }
};

static inline Bin polar(float t,float magnitude) {
    float r=round_small(t*.159154943f);
    float angle=(t-r*6.28125f)-r*.00193530718f;
    float a=__builtin_fabsf(angle);
    float x=a>1.57079633f?pi-a:a;
    float z=x*x;
    float s=x*(1+z*(-.166666667f+z*(.008333333f+z*(-.000198413f+z*(2.755732e-6f-z*2.505211e-8f)))));
    float c=1+z*(-.5f+z*(.041666667f+z*(-.001388889f+z*(2.480159e-5f+z*(-2.755732e-7f+z*2.087676e-9f)))));
    return {magnitude*(a>1.57079633f?-c:c),magnitude*(angle<0?-s:s)};
}

float clamp(float x,float lo,float hi) {
    return x<lo?lo:x>hi?hi:x;
}

float lerp(float a,float b,float x) {
    return a+(b-a)*x;
}

float interpolate(const float* v,int k) {
    float x=k*(63.f/H);
    int j=k==H?62:int(x);
    return lerp(v[j],v[j+1],x-j);
}

struct Spectrum {
    float *roots,*window;
    uint16_t reverse[N];
    Bin root(int i)const{return {roots[2*i],roots[2*i+1]};}
    explicit Spectrum(float* w):roots(w+N),window(w) {
        for(int step=1;step<N;step*=2)for(int k=0;k<step;k++) {
            float t=k*pi/step;
            roots[2*(step+k)]=cosf(t);
            roots[2*(step+k)+1]=-sinf(t);
        }
        for(int j=0;j<N;j++) {
            window[j]=.5f-.5f*cosf(j*pi/H);
            int r=0;
            for(int a=1;a<N;a<<=1)r=(r<<1)|int((j&a)!=0);
            reverse[j]=r;
        }
    }
    template<int Size,int step=1>
    inline void stages(Bin* z,bool inverse) const {
        for(int i=0;i<Size;i+=2*step) {
            for(int j=0;j<step;j++) {
                Bin w=root(j+step);
                Bin y=z[i+j+step]*(inverse?w.conj():w);
                z[i+j+step]=z[i+j]-y;
                z[i+j]=z[i+j]+y;
            }
        }
        if constexpr(2*step<Size) stages<Size,step*2>(z,inverse);
    }
    void inverse_real(Bin* h,Bin* dst)const {
        for(int j=0;j<H;j++) {
            Bin a=h[j],b=h[H-j].conj();
            Bin v=(a-b)*root(H+j).conj();
            dst[reverse[j]>>1]=(a+b+Bin{-v.b,v.a})*(.5f/H);
        }
        stages<H>(dst,true);
    }
};

template<int mask,class Phase>
void excite(const float* x,int frames,Phase& acc,float* carrier,int begin,int end,bool cycle) {
    for(int t=begin/H;t*H<end;t++) {
        float center=expf(clamp(x[85*t+80],4,6.25f));
        float prev=t?expf(clamp(x[85*(t-1)+80],4,6.25f)):center;
        float next=t+1<frames?expf(clamp(x[85*(t+1)+80],4,6.25f)):center;
        int first=t*H<begin?begin-t*H:0,last=end-t*H;
        for(int i=first;i<H&&i<last;i++) {
            float u=(i-127.5f)/256;
            float f=(i<128?lerp(prev,center,u+1):lerp(center,next,u))/24000;
            int k=(t*H+i)&mask;
            float dx;
            if constexpr(mask>=0){
                acc+=uint32_t(f*0x1p32f);
                dx=int32_t(acc^0x80000000u)*0x1p-32f/f;
            }else{
                const double prev=__builtin_floor(acc);
                acc+=f;
                if(cycle){
                    double q=__builtin_floor(acc);
                    carrier[k]=q==prev?2.f:float((q-acc)/f);
                    continue;
                }
                dx=float(acc-__builtin_floor(acc)-.5)/f;
            }
            if(__builtin_fabsf(dx)>=11) {carrier[k]=0;continue;}
            float arg=dx*(pi*.936f);
            float sinc=arg==0?1:sinf(arg)/arg;
            carrier[k]=sinc*(.5f+.5f*cosf(dx*(pi/11)))*__builtin_sqrtf(.96f/f);
        }
    }
}

void pulses(const Spectrum& fft,int u,Bin* now,Bin* prev,const float* x,int frames,const float* carrier,int& pos,float* out) {
    constexpr int roll=128;
    for(;pos<frames*256;pos++) {
        float frac=carrier[pos];
        if(frac>0) continue;
        float frame=(pos+frac+.5f)/128-.5f;
        if(frame>u && u+1<2*frames) break;
        float w=clamp(u-frame,0,1);
        int i=pos/256,j=pos%256;
        int next=j<128?(i?i-1:0):(i+1<frames?i+1:i);
        float hz=lerp(expf(clamp(x[85*i+80],4,6.25f)),expf(clamp(x[85*next+80],4,6.25f)),__builtin_fabsf(j-127.5f)/256);
        float gain=__builtin_sqrtf(24000.f/hz);
        Bin z[N];
        for(int k=0;k<=H;k++){
            float angle=lerp(now[k].b,prev[k].b,w)-pi*k*frac/H;
            float amp=lerp(now[k].a,prev[k].a,w)/N;
            int i=fft.reverse[k];
            z[i]={amp*cosf(angle),amp*sinf(angle)};
            if(k==H || !k) z[i].b=0;
            else z[fft.reverse[N-k]]=z[i].conj();
        }
        fft.stages<N>(z,true);
        for(int k=-roll;k<N-roll;k++){
            int dst=pos+k;
            if(dst<0 || dst>=frames*256) continue;
            float a=k<0?float(k)/roll:k<=64?0:float(k-64)/(N-roll-64);
            out[dst]+=gain*z[(k+N)%N].a*(.5f+.5f*cosf(pi*a));
        }
    }
}
}

struct FilterBank {
    float level[(H+1)*80],phase[(H+1)*80],kernel[3*H+1];

    void fold(const float* magnitude,float* angle,int width,float scale) const {
        for(int k=0;k<=H;k++,angle+=width) {
            for(int i=0;i<width;i++) angle[i]=scale?scale*angle[i]:0;
            for(int j=1-k%2;j<=H;j+=2) {
                float w=kernel[H+k-j]+(j && j<H?kernel[H+k+j]:0);
                for(int i=0;i<width;i++) angle[i]+=w*magnitude[j*width+i];
            }
        }
    }

    void map(const float* x,Bin* bands,const Spectrum&,Bin*) const {
        for(int k=0;k<=H;k++) {
            float a=0,b=0;
            for(int j=0;j<80;j++) {
                a+=level[k*80+j]*x[j];
                b+=phase[k*80+j]*x[j];
            }
            bands[k]={a,b};
        }
    }

    static void response(const float* kernel,const Bin* left,const Bin* right,float u,
                         const float* micro,float* mag,float* arg) {
        int index[H+1],n=0;
        float delta[H+1];
        for(int k=0;k<=H;k++) {
            float a=lerp(left[k].a,right[k].a,u)+micro[k]+.12f;
            float y=clamp(a,-12,1);
            if(a!=y) {index[n]=k;delta[n++]=y-a;}
            mag[k]=y;
            arg[k]=lerp(left[k].b,right[k].b,u)+micro[257+k];
        }
        for(int k=0;k<=H;k++) mag[k]=exponential(mag[k]);
        for(int i=0;i<n;i++) {
            int j=index[i];
            auto x=kernel+H-j,y=kernel+H+j;
            if(j && j<H) {
                for(int k=0;k<=H;k++) arg[k]+=delta[i]*(x[k]+y[k]);
            } else {
                for(int k=0;k<=H;k++) arg[k]+=delta[i]*x[k];
            }
        }
    }
};

template<class S> struct SparseBank {
    static constexpr int taps=16;
    S level[(H+1)*taps];
    float kernel[3*H+1];
    uint8_t start[H+1];

    void map(const float* x,Bin* bands,const Spectrum& fft,Bin* work) const {
        for(int k=0;k<=H;k++) {
            float sum=0;
            for(int j=0;j<taps;j++)sum+=level[k*taps+j]*x[start[k]+j];
            bands[k].a=sum;
        }
        for(int k=0;k<H;k++){
            int i=2*k;
            work[fft.reverse[k]>>1]={bands[i>H?N-i:i].a,bands[i>=H?N-1-i:i+1].a};
        }
        fft.stages<H>(work,false);
        Bin* out=work+H;
        out[0]={};
        for(int k=1;k<H;k++){
            Bin a=work[k],b=work[H-k],w=fft.root(H+k);
            out[fft.reverse[k]>>1]={-w.b*a.b-w.a*b.a,w.b*a.a+w.a*b.b};
        }
        fft.stages<H>(out,true);
        for(int k=0;k<=H;k++)bands[k].b=(k&1?out[k/2].b:out[k/2].a)/H;
    }
};

extern "C" int bank_size() {return sizeof(FilterBank)/sizeof(float);}

extern "C" void fold(const FilterBank* bank,float* p,int c) {
    bank->fold(p,p+257*c,c,1.5f);
    p+=642*c;
    bank->fold(p,p+257,1,1.5f);
}

extern "C" void bank(const float* peaks,FilterBank* b) {
    int hi=1;
    for(int k=0;k<=H;k++) {
        auto a=b->level+80*k;
        float f=2*k;
        while(hi<79 && peaks[hi]<f) hi++;
        float bin=hi-1+clamp((f-peaks[hi-1])/(peaks[hi]-peaks[hi-1]),0,1);
        float sum=0;
        for(int j=0;j<80;j++) {
            float t=(j-bin)/1.15f;
            a[j]=expf(-.5f*t*t);
            sum+=a[j];
        }
        for(int j=0;j<80;j++) a[j]/=sum;
    }
    for(int j=-H;j<=2*H;j++) {
        float a=(j>H?j-N:j)*(pi/N);
        b->kernel[j+H]=(j&1)?-cosf(a)/(H*sinf(a)):0;
    }
    b->fold(b->level,b->phase,80,0);
}

template<class S> void project(const float*,const S*,float*,int,int,int);
extern "C" void project(const float*,const float*,float*,int,int,int);

extern "C" int projection_size() {return tile*642;}

constexpr int spectral_size=4*(H+1)+3*N;

template<class Buffer,class Bank,class S>
void filters(const float* x,const float* hidden,const S* p,int c,float* work,
             const Bank* bases,Buffer& io,int frames,bool cycle,int begin=0,int stop=-1) {
    int pos=0;
    Bin data[2][H+1];
    Spectrum spectrum(io.scratch+4*(H+1));
    Bin input[N+1],*response=input,*outpair=input+H+1;
    float *mag=io.scratch,*arg=mag+H+1;
    Bin bands[2][H+1];
    if(stop<0)stop=2*frames;
    if(begin){
        int k=begin/2;
        bases->map(x+85*(k-1),bands[(k-1)%2],spectrum,input);
        bases->map(x+85*k,bands[k%2],spectrum,input);
    }
    for(int u=begin;u<stop;u++) {
        int remaining=2*frames-u;
        if(!(u%tile)) project(hidden+u*c,p,work,remaining<tile?remaining:tile,c,642);
        const float* micro=work+(u%tile)*642;
        int left=(u-1)/2;
        int right=u+1==2*frames?frames-1:(u+1)/2;
        if(!u || (left!=right && u%2)) bases->map(x+85*right,bands[right%2],spectrum,input);
        float frac=u%2?.25f:.75f;
        float voicing=lerp(x[85*left+82],x[85*right+82],frac);
        FilterBank::response(bases->kernel,bands[left%2],bands[right%2],frac,micro,mag,arg);
        int origin=u*128-192;
        io.fill(origin+N);
        for(int j=0;j<N;j++) {
            int pos=origin+j;
            bool valid=pos>=0 && pos<frames*256;
            int k=pos&Buffer::mask;
            input[spectrum.reverse[j]]={valid&&!cycle?io.carrier[k]*spectrum.window[j]:0,valid?io.noise[k]*spectrum.window[j]:0};
        }
        spectrum.stages<N>(input,false);
        float *harmonic=arg+H+1,*breath=harmonic+H+1;
        for(int k=0;k<=H;k++) {
            harmonic[k]=interpolate(micro+514,k);
            breath[k]=interpolate(micro+578,k);
        }
        for(int k=0;k<=H;k++) {
            float odds=exponential(harmonic[k]+5*voicing-2.35f-2.f*k/H);
            harmonic[k]=odds/(1+odds);
            breath[k]=exponential(clamp(breath[k],-3,3))/(1+.778800783f*odds);
        }
        if(cycle) for(int k=0;k<=H;k++) data[u%2][k]={mag[k]*harmonic[k],arg[k]};
        input[N]=input[0];
        for(int k=0;k<=H;k++) {
            Bin g=input[k],h=input[N-k].conj();
            Bin tone=(g+h)*.5f;
            Bin air={(g.b-h.b)*.5f,(h.a-g.a)*.5f};
            response[k]=polar(arg[k],mag[k])*(tone*harmonic[k]+air*breath[k]);
        }
        response[0].b=response[H].b=0;
        if(cycle) pulses(spectrum,u,data[u%2],data[u?(u-1)%2:0],x,frames,io.carrier,pos,io.out);
        spectrum.inverse_real(response,outpair);
        for(int j=0;j<H;j++){
            int k=origin+2*j;
            if(k>=0&&k<frames*256){
                io.out[k&Buffer::mask]+=outpair[j].a*spectrum.window[2*j]*(2.f/3);
                io.out[(k+1)&Buffer::mask]+=outpair[j].b*spectrum.window[2*j+1]*(2.f/3);
            }
        }
        io.flush(u+1==2*frames?frames*H:origin+128);
    }
}

struct Buffer {
    static constexpr int mask=-1;
    const float *carrier,*noise;
    float* out;
    float* scratch;
    void fill(int){}
    void flush(int){}
};

extern "C" void synth(const float* x,const float* hidden,const float* p,int c,float* work,
                      const FilterBank* bases,const float* noise,
                      float phase,float* carrier,float* out,int frames,int cycle) {
    double acc=cycle?phase:phase+.5;
    excite<-1>(x,frames,acc,carrier,0,frames*H,cycle);
    for(int i=0;i<frames*H;i++)out[i]=0;
    float scratch[spectral_size];
    Buffer io{carrier,noise,out,scratch};
    filters(x,hidden,p,c,work,bases,io,frames,cycle);
}
