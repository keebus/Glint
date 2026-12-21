#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "signal.cpp"

struct Rule { const char *word,*phones; };
#include "voice.h"

template<class T,int K> constexpr int countof(const T (&)[K]){return K;}
template<class T> T bound(T x,T a,T b){return x<a?a:x>b?b:x;}
int nearest(double x){return int(x+.5);}
double bell(double x){return exp(-.5*x*x);}

#ifndef DARIAN_DEVICE
constexpr int T=640,F=2400,W=F;
static FilterBank basis;
#endif
constexpr int larger(int a,int b){return a>b?a:b;}
#include "layers.cpp"

template<int L>
constexpr int radius(const int (&layers)[L][3]){
    int sum=0;
    for(auto& l:layers)sum+=l[2];
    return sum;
}
constexpr int aligned(int n){return (n+15)/16*16;}
constexpr int lead=aligned(2*radius(r_before));

constexpr int halo=2*radius(v_temporal)+radius(v_fine)+1;
constexpr int edge=(halo+tile-1)/tile*tile;
constexpr int margin=lead+aligned(2*radius(r_after)+halo),stride=W-2*margin;
constexpr int width=larger(C,2*V);
constexpr bool windowed=W<F;
static float tmp[larger(W*width,windowed?4*C*(C+1):4*T*C)],z[W*width];
constexpr int trim=windowed?margin-edge:0,spanFrames=W-2*trim;
constexpr int rows=larger(85*spanFrames,larger(W*larger(C,26),36*T));
constexpr int features=larger(larger(rows,2*F),windowed?4*C*(C+1):2*tile*countof(labels));
constexpr int stateSize=features+5*F+(windowed?T*C:0);
constexpr int workspace=larger(stateSize+larger(W*C,tile*642),windowed?4*T*C:0);
#ifdef DARIAN_COMPACT
static float x[larger(workspace,2*countof(labels)*(G+1))];
#else
static float x[workspace];
#endif
static float* const h=x+stateSize;
static float *const pros=x+features,*const contextCache=pros+5*F;
static_assert(W*width>=130*G && W*width>=T*D && W>=T);
#ifdef DARIAN_DEVICE
static_assert(countof(z)>=1280 && 4*C*(C+1)<=features && 4*G*(G+1)<=countof(x) && 4*V*(V+1)<=W*C);
#endif

float half(const unsigned char* p){
    int u=p[0]+256*p[1],e=(u>>10)&31;
    return ldexpf(float((u&1023)+(e?1024:0))*(u&32768?-1:1),(e?e:1)-25);
}

void unpack(const unsigned char*& p,float*& w,int n,int b){
    if(n<0){
        for(int j=0;j<-n;j++,p+=2)*w++=half(p);
        return;
    }
    int groups=(n+63)/64;
    auto q=p+2*groups;
    for(int j=0;j<n;j+=64){
        float scale=half(p+2*(j/64));
        for(int k=j;k<j+64&&k<n;k++){
            auto a=q+k*b/8;
            int v=(a[0]+a[1]*256)>>(k*b%8);
            *w++=((v&((1<<b)-1))-(1<<(b-1)))*scale;
        }
    }
    p=q+groups*8*b;
}

#ifndef DARIAN_DEVICE
void setup(){
    auto p=(const unsigned char*)packed;
    float* w=weights;
    for(int i=0;i<countof(sizes);i++)unpack(p,w,sizes[i],i<english_count?eb:wb);
    float freq[80];
    for(int i=0;i<80;i++)freq[i]=peaks[i];
    bank(freq,&basis);
    fold(&basis,v_proj,V);
}
#endif

struct Random {
    uint32_t state;
    bool next=false;
    double spare=0;
    Random(uint32_t seed):state(seed?seed:1){}
    uint32_t step(){
        state^=state<<13;
        state^=state>>17;
        state^=state<<5;
        return state;
    }
    double uniform(){return (step()+.5)*0x1p-32;}
    float sample(){
        uint32_t v=step();
        return ((2*(v&65535)+1)+2.f*(v&0xffff0000u))*0x1p-33f;
    }
    double draw(){
        if(!(next=!next))return spare;
        double radius=sqrt(-2*log(uniform())),a=6.283185307179586*uniform();
        spare=radius*sin(a);
        return radius*cos(a);
    }
};

template<int L>
void blocks(float* y,int n,int c,const int (&layers)[L][3],bool left=false,bool right=false){
    int border=0;
    for(auto& l:layers){
#ifdef DARIAN_DEVICE
        float* cache=&layers[0]==&v_temporal[0]?z:&layers[0]==&v_fine[0]?h:x;
        if(windowed&&!l[2])cache=tmp;
        auto p=(const unsigned char*)packed+l[1];
        int bits=&layers[0]==&g_body[0]?eb:wb,u=(l[2]?2:3)*c;
        float* w=cache;
        unpack(p,w,u*c,bits);
        unpack(p,w,-u,bits);
        unpack(p,w,l[2]?u*c:c*c,bits);
        unpack(p,w,-c,bits);
#else
        auto cache=weights+l[1];
#endif
        border+=2*l[2];
        if(l[2])mix_rows(y,weights+l[0],tmp,n,c,l[2],cache,left?border:0,right?n-border:n);
        else attend(y,weights+l[0],windowed?x:tmp,n,c,cache);
    }
}

template<class S> void head(const float* in,const S* p,float* out,int n,int c,int b){
    norm(in,p,tmp,n,c);
    project(tmp,p+2*c,out,n,c,b);
}

template<class S> void mlp(const float* in,const S* p,float* out,int n,int a,int b,int mid){
    project(in,p,tmp,n,a,mid);
    for(int j=0;j<n*mid;j++)tmp[j]/=1+expf(-tmp[j]);
    project(tmp,p+(a+1)*mid,out,n,mid,b);
}


#include "lexicon.h"

void spell(const char* w,char* buf){
    *buf=0;
    for(;*w;w++){
        char s[]={*w,0};
        const char* p=*w=='a'?"\213":lex(s);
        if(p)strcat(buf,p);
    }
}

const char* lookup(const char* w,char* buf){
    if(auto phones=lex(w))return phones;
    int n=strlen(w)+2,k=countof(labels);
    for(int i=0;i<n;i++){
        int a=!i?1:i==n-1?2:w[i-1]=='\''?3:w[i-1]-'a'+4;
        for(int j=0;j<G;j++)z[i*G+j]=g_emb[a*G+j];
    }
    blocks(z,n,G,g_body);
    norm(z,g_proj,tmp,n,G);
#ifdef DARIAN_COMPACT
    static_assert(countof(z)>=2*tile*countof(labels));
    auto src=(const unsigned char*)packed+spelling_offset;
    float* weights=x;
    unpack(src,weights,2*k*G,eb);
    unpack(src,weights,-2*k,eb);
    const float* projection=x;
    float* scores=z;
#else
    const float* projection=g_proj+2*G;
    float* scores=x;
#endif
    int last=0,j=0;
    for(int i=0;i<n*2;i++){
        int slot=i%(2*tile);
        if(!slot)project(tmp+i/2*G,projection,scores,bound(n-i/2,1,tile),G,2*k);
        auto p=scores+slot*k;
        int a=0;
        for(int h=1;h<k;h++)if(p[h]>p[a])a=h;
        if(a&&a!=last)buf[j++]=labels[a];
        last=a;
    }
    buf[j]=0;
    if(!j)spell(w,buf);
    return buf;
}

#include "words.h"

struct Phrase {
    int n=1,t[T]={1},s[T]={},l[T]={},phones=0;
    bool wh=false,brief=false,prev=false,more=false;
    uint32_t seed=Seed;
    double delta[26]={};
    bool add(int q){
        if(n==T)return false;
        t[n]=q%80;
        s[n++]=q/80;
        phones+=q%80>=17;
        return true;
    }
    bool tokens(const Word* a,int len,bool comma){
        Word blank;
        wh=a[0].in(" where when how why what who which ");
        brief=len<=5;
        for(int i=0;i<len;i++){
            auto& w=a[i];
            if(w.mark){
                if(t[n-1]!=w.mark&&!add(w.mark))return false;
                continue;
            }
            auto& left=i?a[i-1]:blank;
            auto& right=i+1<len?a[i+1]:blank;
            bool join=w.is("the")&&left.in(" in of to on at for with from and ");
            if(t[n-1]>=17&&!join&&!add(3))return false;
            char buf[2049];
            const char* p=nullptr;
            bool soft=false;
            if(w.caps&&strlen(w.w)>1&&strlen(w.w)<=5&&(!strpbrk(w.w,"aeiouy")||w.in(initials))){
                spell(w.w,buf);
                p=buf;
            }
            if(w.is("read")&&!left.in(" had has have already just "))p="\044\201\024";
            if(left.in(helpers)||(!*left.w&&right.in(objects)))
                for(auto r:verbs)if(w.is(r.word))p=r.phones;
            if(!p)for(auto r:nouns)if(w.is(r.word))p=r.phones;
            if(!p&&w.in(weak)&&(*right.w||w.in(" a the i "))){
                if(w.in(" to the ")&&*right.w&&((unsigned char)*lookup(right.w,buf))%80>=43)
                    p=w.is("the")?"\032\057":"\023\070";
                if(!p)for(auto r:reduce)if(w.is(r.word))p=r.phones;
                soft=!p;
            }
            if(!p)p=lookup(w.w,buf);
            for(;*p;p++)if(!add((unsigned char)*p%(soft?80:256)))return false;
        }
        return (!comma||add(5))&&add(2);
    }

    __attribute__((noinline)) int read(const char* src,int& i,int& cut,int& mark){
        Text input;
        if(!input.parse(src))return -1;
        auto words=input.words;
        int size=input.n;
        while(i<size&&words[i].mark)i++;
        if(i==size)return -1;
        if(!cut){
            cut=size-i;
            for(int j=1;j<cut;j++)if(words[i+j].mark>=6&&words[i+j].mark<=8){cut=j+1;break;}
            if(cut>27){
                cut=24;
                for(int j=26;j>=9;j--)if(words[i+j].mark){cut=j+1;break;}
            }
        }
        mark=words[i+cut-1].mark;
        more=i+cut<size;
        return tokens(words+i,cut,more&&!mark)&&(n<=174||cut==1);
    }

    void context(float* ctx){
        int rank=0;
        for(int i=0;i<n;i++){
            auto boundary=[&](int dir,int type){
                int j=i;
                for(;j>0&&j<n-1;j+=dir){
                    int q=t[j];
                    if(type==0?q<17:type==1?(q>=5&&q<=10)||q==15||q==16:s[j]&&q>=43)break;
                }
                return j;
            };
            int q=t[i],a=boundary(-1,0),b=boundary(1,0),c=boundary(-1,1),d=boundary(1,1);
            rank+=q>=17;
            auto v=x+i*36;
            int bits[]={q>=17,q>=43,q>=43&&s[i],q==3,q==5,q==7,q==8,t[d]==7,t[d]==8,t[d]==5,
                        t[c]==5,(q>=17&&q<=31&&q%2)||q==39,q>=32&&q<=38};
            for(int j=0;j<13;j++)v[j]=bits[j];
            v[13]=float(i-a)/(b-a+1);
            v[14]=float(b-i)/(b-a+1);
            v[15]=float(i-c)/(d-c+1);
            v[16]=float(d-i)/(d-c+1);
            v[17]=(rank+.5)/(phones+1);
            v[18]=log1p(b-a)/3;
            v[19]=log1p(d-c)/4;
            int steps[]={i-a,b-i,i-c,d-i,i-boundary(-1,2),boundary(1,2)-i,i,n-1-i};
            for(int j=0;j<8;j++){
                v[20+j*2]=exp(-steps[j]*.45);
                v[21+j*2]=exp(-steps[j]*.08);
            }
        }
        if(r_takes){
            Random rng((seed+63)*0x9e3779b9u);
            for(int j=0;j<16;j++){
                double u=bound(rng.draw(),-1.9,1.9)*.62;
                for(int i=0;i<26;i++)delta[i]+=r_takes[16*i+j]*u;
            }
        }
        int m=t[n-2];
        bool lead=brief&&more;
        int style=styles[m==8?1:m==7&&!wh?2:lead?3:prev?4:0];
        double rate=m==8?(more?.64:.36):m==7?(wh?.04:.145):lead?.36:prev?.11:0;
        double bias[]={prev?-.055:.03,brief?.39:.3,.06,brief?-.19:.09,-.08};
        double weights[]={.75,.86,.51,.65,.55};
        float profile[5],turns[C];
        for(int j=0;j<5;j++)profile[j]=neutral[j]+rate*(excited[j]-neutral[j])+bias[j]+weights[j]*bound(delta[j],-.73,.73);
        project(profile,r_profile,turns,1,5,C);
        project(x,r_info,z,n,36,C);
        for(int i=0;i<n;i++)for(int j=0;j<C;j++)
            z[i*C+j]+=r_phone[t[i]*C+j]+.31*r_stress[s[i]*C+j]+.21*r_style[style*C+j]+.47*turns[j];
        blocks(z,n,C,r_encode);
        norm(z,r_post,ctx,n,C);
    }

    double contour(int k,double r){
        double a=6*bound((r-.03)/.94,0.,1.);
        int j=int(a);
        return (1+j-a)*delta[k+j]+(a-j)*delta[k+(j<6?j+1:j)];
    }

    int timing(float* ctx,double speed,bool end){
        mlp(ctx,r_duration,x,n,C,2,D);
        l[0]=16;
        l[n-1]=20;
        for(int i=1;i<n-1;i++){
            int d=nearest(expm1(bound(x[2*i]*.65+2.1,0.,5.))/speed);
            l[i]=t[i]>=17?bound(d,2,60):x[2*i+1]>0?bound(d,1,90):0;
        }
        if(end){
            l[n-2]=0;
            for(int i=n-3;i>0;i--){
                if(t[i]>=43){l[i]=bound(nearest(1.09*l[i]),8,90);break;}
                if(t[i]>=17)l[i]=bound(l[i],i==n-3?8:4,90);
            }
        }
        bool final=false;
        for(int i=n-2;i>0;i--){
            if(t[i]<17)final=t[i]>=5&&t[i]<=10;
            if(t[i]==3&&l[i]<14)l[i]=0;
            if(t[i]<43)continue;
            l[i]=bound(nearest(l[i]*(s[i]==1?(final?1.14:1.09):s[i]?1.:.92)),2,90);
        }
        int start=1;
        bool strong=false;
        if(end)for(int i=1;i<n-1;i++){
            if(t[i]>=17){strong|=s[i]>0;continue;}
            if(t[i]==3&&!strong){
                double rest=0;
                for(int j=start;j<i;j++){
                    double u=l[j]*(t[j]>=43?.86:.9132)+rest;
                    l[j]=bound(nearest(u),2,90);
                    rest=u-l[j];
                }
            }
            if(t[i]>=5&&t[i]<=10&&i<n-2&&l[i]>4)l[i]=bound(nearest(.78*l[i]),4,90);
            start=i+1;
            strong=false;
        }
        int rank=0;
        double rest=0;
        if(r_takes)for(int i=1;i<n-1;i++)if(t[i]>=17){
            double u=l[i]*exp(.95*bound(contour(19,(rank+.5)/phones),-.21,.21))+rest;
            l[i]=bound(nearest(u),2,70);
            rest=bound(u-l[i],-.5,.5);
            rank++;
        }
        if(n>3){
            auto hold=[&](int i,int d){l[i]=bound(l[i],nearest(d/speed),90);};
            if(end&&t[1]==18&&(t[2]==35||t[2]==36))l[1]=bound(l[1],8,90);
            if(t[1]==31||t[1]==26)hold(1,5);
            if(t[1]>=35&&t[1]<=38)hold(1,7);
            if(t[1]>=17&&t[1]<43&&t[2]>=43&&t[3]<17)hold(2,6);
            for(int i=1;i<n-1;i++)if(t[i]==44&&t[i-1]<17&&t[i+1]<17)hold(i,5);
        }
        int frames=0;
        for(int i=0;i<n;i++)frames+=l[i];
        return frames;
    }

    void phrase(int f,bool end){
        float *p=pros;
        auto smooth=[&](int radius){
            for(int i=0;i<f;i++){
                double sum=0;
                int a=bound(i-radius,0,f),b=bound(i+radius+1,0,f);
                for(int j=a;j<b;j++)sum+=p[5*j];
                x[i]=sum/(b-a);
            }
        };
        smooth(3);
        for(int i=0;i<f;i++)p[5*i]=x[i];
        int m=t[n-2],first=0,last=0,count=0;
        double aim=m==6?(!prev&&more?-.22:prev?-.33:-.42):m==7?(wh?-.38:.55):-.1;
        double sum=0;
        float marks[F]={};
        for(int i=0,pos=0;i<n;pos+=l[i++]){
            if(t[i]<43)continue;
            if(!count)first=pos;
            for(int j=pos;j<pos+l[i];j++)sum+=p[5*j];
            count+=l[i];
            last=pos+l[i]-2;
            if(!s[i])continue;
            double a=expr[2]*(s[i]==1?1:.38),c=pos+l[i]*.35,width=bound(l[i]*.85,5.,10.);
            for(int j=bound(pos-20,0,f);j<pos+l[i]+24&&j<f;j++){
                double u=(j-c)/width;
                marks[j]+=a*(bell(u)-.72*bell(u-1.6));
            }
        }
        if(end&&count){
            const double center=sum/count,diff=bound(center+aim-p[5*last],-.6,.88);
            for(int i=first;i<f;i++){
                int j=i-last;
                double arc=.82*diff*bell(j/11.);
                p[5*i]=center+1.55*tanh((p[5*i]-center+arc)/1.55);
                if(j>-10)p[5*i+4]+=.15*bell(j/10.);
            }
        }
        sum=0;
        double total=0;
        smooth(6);
        for(int i=0;i<f;i++){
            double k=bound(p[5*i+2]+.3,0.,1.);
            total+=k;
            sum+=k*p[5*i];
            x[f+i]=p[5*i+4];
        }
        double mid=sum/(total>1?total:1);
        for(int i=0;i<f;i++){
            double rise=x[f+bound(i+2,0,f-1)]-x[f+bound(i-2,0,f-1)];
            double motion=marks[i]+expr[3]*rise+expr[1]*(p[5*i]-x[i]);
            p[5*i]=mid+bound(expr[0]*(p[5*i]-mid)+motion,-1.58,1.78);
            p[5*i+4]+=.16*marks[i];
        }
        int rank=0;
        if(r_takes)for(int i=0,pos=0;i<n;pos+=l[i++]){
            if(t[i]<17)continue;
            for(int j=0;j<l[i];j++){
                double r=(rank+(j+.5)/l[i])/phones;
                p[5*(pos+j)]+=.74*bound(contour(5,r),-.51,.51);
                p[5*(pos+j)+4]+=.62*bound(contour(12,r),-.24,.24);
            }
            rank++;
        }
    }

    void expand(const float* ctx,int offset,int f,int total)const{
        float* time=x;
        for(int i=0,k=-offset;i<n&&k<f;k+=l[i++]){
            int len=l[i];
            for(int j=larger(0,-k);j<len&&k+j<f;j++,time+=8){
                double u=(j+.5)/len;
                time[0]=u;
                time[1]=u*u;
                time[2]=.4*log1p(len);
                time[3]=exp(-.5*(j+.5));
                time[4]=exp(-.5*(len-j-.5));
                time[5]=fabs(u-.5);
                time[6]=sin(3.141592653589793*u);
                time[7]=cos(3.141592653589793*u);
            }
        }
        mlp(x,r_time,z,f,8,C,C);
        for(int i=0,k=-offset;i<n&&k<f;k+=l[i++])
            for(int j=larger(0,k);j<k+l[i]&&j<f;j++)
                for(int a=0;a<C;a++)z[j*C+a]+=ctx[i*C+a];
        blocks(z,f,C,r_before,offset>0,offset+f<total);
    }

    double decode(int total,int start=0,double floor=1e9)const{
        constexpr int pad=windowed?trim-lead:0;
        int from=larger(0,start-trim),end=bound(start+spanFrames+trim,0,total);
        if(total>spanFrames)expand(contextCache,from,end-from,total);
        int offset=larger(0,start-pad),f=bound(start+spanFrames+pad,0,total)-offset;
        float* p=pros+5*offset;
        for(int i=0;i<f;i++)for(int j=0;j<13;j++){
            double angle=p[5*i]*partial[j];
            x[i*26+j]=cos(angle);
            x[i*26+j+13]=sin(angle);
        }
        project(p,r_pcond,h,f,5,C);
        mlp(x,r_f0code,x,f,26,C,C);
        for(int i=0;i<f*C;i++)h[i]+=z[(offset-from)*C+i]+x[i];
        blocks(h,f,C,r_after,offset>0,offset+f<total);
        int skip=start-offset;
        p+=skip*5;
        f=bound(total-start,0,spanFrames);
        head(h+skip*C,r_out,x,f,C,80);
        for(int i=f-1;i>=0;i--){
            for(int j=79;j>=0;j--)x[i*85+j]=x[i*80+j]+.54*p[i*5+4];
            memcpy(x+i*85+80,p+i*5,5*sizeof(float));
        }
        double carry=floor;
        int j=n-1,k=total-start;
        while(j>0&&t[j]<17)k-=l[j--];
        if(ends()&&t[j]>=32&&t[j]<=34){
            for(int i=larger(0,k-bound(l[j],0,18));i<k&&i<f;i++){
                if(i==stride)carry=floor;
                float* a=x+85*i;
                double hi=0;
                for(int q=40;q<80;q++)hi+=a[q]/40.;
                if(hi<floor)floor=hi;
                double gain=bound((a[81]+.09)*1.4,0.,1.)*bound(hi-floor-.17,0.,.89);
                for(int q=0;q<80;q++)a[q]-=gain*bound((q-7)/27.,0.,1.);
            }
        }
        return carry;
    }

    bool ends()const{return t[n-2]>=6&&t[n-2]<=8;}

    __attribute__((noinline)) int plan(double speed){
        float* ctx=windowed?contextCache:h;
        context(ctx);
        int f=timing(ctx,speed,ends());
        if(f>F)return 0;
        for(int i=0;;i+=W-2*lead){
            int size=bound(f-i,0,W),skip=i?lead:0;
            expand(ctx,i,size,f);
            head(z+skip*C,r_prosody,pros+5*(i+skip),size-skip,C,5);
            if(i+size==f)break;
        }
        phrase(f,ends());
        if(f<=spanFrames)decode(f);
        return f;
    }
};

void controls(int f,bool air){
    project(x,v_pre,h,f,85,V);
    blocks(h,f,V,v_temporal);
    head(h,temporal_norm,z,f,V,2*V);
    blocks(z,2*f,V,v_fine);
    norm(z,fine_norm,tmp,2*f,V);
    for(int i=0;i<f;i++){
        float* a=x+85*i;
        for(int j=0;j<80;j++)a[j]=a[j]*2.3-6;
        a[80]=a[80]/2.4+log(150.);
        for(int j=81;j<84;j++)a[j]=(a[j]+1)*.5;
        a[84]=a[84]*2-4;
        if(air){a[82]=-9;continue;}
        double room=bound((-a[84]-4.15)/1.9,0.,1.);
        double breath=room*bound((.8-a[81])*1.5,0.,1.);
        a[82]-=1.7*breath;
        for(int j=0;j<80;j++)a[j]-=.98*room*breath;
    }
}

template<class Emit>
bool phrases(const char* src,double speed,uint32_t seed,Emit emit){
    if(!(speed>=.5&&speed<=2))return false;
    int part=0,cut=0;
    for(int i=0;;){
        Phrase a;
        a.seed=seed+17*part;
        a.prev=part>0;
        int mark;
        int valid=a.read(src,i,cut,mark);
        if(valid<0)return part>0;
        int f=valid?a.plan(speed):0;
        if(f){
            if(!emit(a,f,mark))return false;
            if(!a.more)return true;
            part++;
            i+=cut;
            cut=0;
        }else{
            if(cut<=1)return false;
            cut=(cut+1)/2;
        }
    }
}

#ifdef DARIAN_DEVICE
#include "stream.h"
#else
void wave(int f,Random& rng,float* audio,bool air=false){
    static float noise[F*256],carrier[F*256];
    controls(f,air);
    for(int i=0;i<f*256;i++)noise[i]=rng.uniform();
    for(int i=0;i<f*256;i+=2){
        float radius=sqrtf(-2*logf(noise[i]));
        Bin pair=polar(6.28318530718f*noise[i+1],radius);
        noise[i]=pair.a;
        noise[i+1]=pair.b;
    }
    synth(x,tmp,v_proj,V,h,&basis,noise,.31f,carrier,audio,f,0);
}

int gap(const float* wave,int n,int step){
    int i=0;
    while(i<n&&fabsf(wave[i*step])<.003f)i++;
    return i>330?i-330:0;
}

double rms(const float* x,int n){
    double sum=0;
    for(int i=0;i<n;i++)sum+=double(x[i])*x[i];
    return sqrt(sum/n);
}

bool inhale(float* join,int left,int right,uint32_t seed){
    if(!r_breath)return false;
    int lead=gap(join-1,left,-1),tail=gap(join,right,1);
    int room=(lead+tail)/256;
    if(room<10)return false;
    Random rng((seed+173)*0x85ebca6bu);
    float v[70],breath[31*256];
    memcpy(v,r_breath,sizeof v);
    for(int i=1;i<7;i++){
        double u=bound(rng.draw(),-1.74,1.74)*.91;
        for(int j=0;j<70;j++)v[j]+=u*r_breath[70*i+j];
    }
    int n=bound(nearest(exp(double(v[69]))),12,31);
    if(room<n)n=room;
    auto at=[&](int i,double u,int count){
        double a=bound(u,0.,double(count-1));
        int j=int(a);
        return v[i+j]*(1+j-a)+v[i+bound(j+1,0,count-1)]*(a-j);
    };
    for(int i=0;i<n;i++){
        double t=(i+.5)/n,w=bound((t-.125)/.375,0.,2.),e=at(0,t*8,9)-5.38;
        int j=int(w);
        float* a=x+i*85;
        for(int k=0;k<80;k++){
            auto band=[&](int l){return at(9+20*l,(k-1.5)/4,20);};
            double level=band(j)*(1+j-w)+band(bound(j+1,0,2))*(w-j);
            a[k]=(level+e+6)/2.3;
        }
        a[80]=-.4f;a[81]=a[82]=a[83]=-1;a[84]=(e+4)*.5;
    }
    wave(n,rng,breath,true);
    int length=n*256,pivot=lead-nearest(.52*(lead+tail-length));
    double gain=.011*rms(join-left,left)/fmax(rms(breath,length),1e-5);
    for(int i=0;i<length;i++){
        double w=sin(1.570796*bound((i<length/2?i:length-1-i)/570.,0.,1.));
        join[i-pivot]+=gain*w*w*breath[i];
    }
    return true;
}

int render(const char* src,float* out,int capacity,double speed=1.,uint32_t seed=Seed){
    int size=0,elapsed=0,last=0;
    bool finished=false;
    bool ok=phrases(src,speed,seed,[&](const Phrase& a,int f,int m){
        if(size+f*256>capacity)return false;
        Random rng(a.seed^0x39a79u);
        wave(f,rng,out+size);
        int lead=0;
        if(a.prev){
            while(lead<1280&&fabsf(out[size+lead])<.001f)lead++;
            if(lead==1280)memmove(out+size,out+size+lead,(f*256-lead)*sizeof(float));
            else lead=0;
        }
        int length=f*256-lead;
        if(finished&&elapsed>=42960&&length>=22080&&inhale(out+size,last,length,a.seed))elapsed=-33000;
        last=length;
        elapsed+=length;
        finished=m>=6&&m<=8;
        size+=length;
        return true;
    });
    if(!ok)return 0;
    float peak=.1f;
    for(int i=0;i<size;i++)if(fabsf(out[i])>peak)peak=fabsf(out[i]);
    for(int i=0;i<size;i++)out[i]*=.85/peak;
    return size;
}
#endif
