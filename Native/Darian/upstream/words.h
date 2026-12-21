struct Word {
    char w[129]={};
    int mark=0;
    bool caps=false;
    bool is(const char* v)const{return !strcmp(w,v);}
    bool in(const char* list)const{
        if(!*w)return false;
        char key[131];
        key[0]=' ';
        strcpy(key+1,w);
        strcat(key," ");
        return strstr(list,key);
    }
};

static const char punct[]=",.?!;:";
static bool digit(char c){return c>='0'&&c<='9';}
static bool letter(char c){return (c|32)>='a'&&(c|32)<='z';}
static const char* small[]={
    "zero","one","two","three","four","five","six","seven","eight","nine",
    "ten","eleven","twelve","thirteen","fourteen","fifteen","sixteen","seventeen","eighteen","nineteen"
};

struct Text {
    #ifdef DARIAN_DEVICE
    Word words[96];
#else
    Word words[512];
#endif
    int n=0;
    bool valid=true;

    void add(const char* s,bool caps=false,int mark=0){
        if(n==countof(words)){valid=false;return;}
        auto& w=words[n++];
        strcpy(w.w,s);
        w.caps=caps;
        w.mark=mark;
    }

    void cardinal(uint64_t x){
        static const char* tens[]={"","","twenty","thirty","forty","fifty","sixty","seventy","eighty","ninety"};
        if(x<20){add(small[x]);return;}
        if(x<100){
            add(tens[x/10]);
            if(x%10)add(small[x%10]);
            return;
        }
        static const struct {uint64_t scale;const char* size;} groups[]={
            {1000000000000ULL,"trillion"},{1000000000,"billion"},{1000000,"million"},{1000,"thousand"},{100,"hundred"}
        };
        for(auto g:groups)if(x>=g.scale){
            cardinal(x/g.scale);
            add(g.size);
            if(x%g.scale)cardinal(x%g.scale);
            return;
        }
    }

    void ordinal(){
        static const Rule forms[]={{"one","first"},{"two","second"},{"three","third"},{"five","fifth"},
                                   {"eight","eighth"},{"nine","ninth"},{"twelve","twelfth"}};
        if(!n||!valid)return;
        auto& q=words[n-1];
        for(auto r:forms)if(q.is(r.word)){strcpy(q.w,r.phones);return;}
        int j=strlen(q.w)-1;
        if(q.w[j]=='y')strcpy(q.w+j,"ieth");
        else strcat(q.w,"th");
    }

    const char* numeric(const char* p){
        bool money=*p=='$';
        p+=money;
        const char* start=p;
        uint64_t x=0;
        int digits=0;
        while(digit(*p)){
            if(digits++<16)x=x*10+(*p-'0');
            p++;
            if(*p==','&&digit(p[1])&&digit(p[2])&&digit(p[3])&&!digit(p[4]))p++;
        }
        bool decimal=*p=='.'&&digit(p[1]);
        bool order=false;
        if(!decimal&&p[0]&&p[1]&&!letter(p[2])&&!digit(p[2])){
            char suffix[]={char(p[0]|32),char(p[1]|32),0};
            order=!strcmp(suffix,"st")||!strcmp(suffix,"nd")||!strcmp(suffix,"rd")||!strcmp(suffix,"th");
        }
        if(!money&&digits<=2&&*p==':'&&p[1]>='0'&&p[1]<='5'&&digit(p[2])){
            cardinal(x);
            int minute=10*(p[1]-'0')+p[2]-'0';
            if(!minute)add("o'clock");
            else {if(minute<10)add("oh");cardinal(minute);}
            return p+3;
        }
        int cents=money&&decimal?10*(p[1]-'0')+(digit(p[2])?p[2]-'0':0):0;
        if(digits>=16||(!money&&!decimal&&!order&&digits>1&&*start=='0')){
            for(auto q=start;q<p;q++)if(digit(*q))add(small[*q-'0']);
        }else if(!money&&!decimal&&!order&&((x>=1100&&x<2000)||(x>=2010&&x<2100))){
            cardinal(x/100);
            if(!(x%100))add("hundred");
            else {if(x%100<10)add("oh");cardinal(x%100);}
        }else if(x||!cents)cardinal(x);
        if(money){
            if(x||!cents)add(x==1?"dollar":"dollars");
            if(cents){
                if(x)add("and");
                cardinal(cents);
                add(cents==1?"cent":"cents");
            }
        }else if(order){
            ordinal();
            return p+2;
        }else if(decimal)add("point");
        if(decimal)for(p++;digit(*p);p++)if(!money)add(small[*p-'0']);
        return p;
    }

    const char* word(const char* p){
        static const Rule titles[]={{"dr","doctor"},{"mr","mister"},{"mrs","missus"},{"ms","miz"},
                                    {"prof","professor"},{"sr","senior"},{"jr","junior"},{"st","saint"}};
        if(p[1]=='.'&&letter(p[2])&&p[3]=='.'){
            while(letter(*p)&&p[1]=='.'){
                char single[]={char(*p|32),0};
                add(*single=='a'?"ay":single);
                p+=2;
            }
            return p;
        }
        char s[129]={};
        int len=0;
        bool caps=true;
        for(;letter(*p)||(*p=='\''&&letter(p[1]));p++){
            if(len==128){valid=false;return p;}
            s[len++]=*p|32;
            if(*p>='a')caps=false;
        }
        if(*p=='.')for(auto a:titles)if(!strcmp(a.word,s)){
            add(a.phones);
            return p+1;
        }
        add(s,caps);
        return p;
    }

    bool parse(const char* text){
        constexpr int capacity=8192;
        static_assert(sizeof(tmp)>=capacity);
        auto clean=reinterpret_cast<char*>(tmp);
        int k=0;
        for(auto p=(const unsigned char*)text;*p;p++){
            if(k>capacity-9)return false;
            if(*p<128)clean[k++]=*p;
            else if(*p==195&&p[1]>=128&&p[1]<192){
                const char latin[]="aaaaaaaceeeeiiiidnoooooxouuuuypsaaaaaaaceeeeiiiidnoooooxouuuuypy";
                clean[k++]=latin[*++p-128];
            }else if(*p==226&&p[1]==128&&p[2]){
                unsigned c=p[2];
                if(c==152||c==153)clean[k++]='\'';
                if(c==147||c==148)clean[k++]=',';
                if(c==166)clean[k++]='.';
                p+=2;
            }else if(*p==226&&p[1]==136&&p[2]==146){clean[k++]='-';p+=2;}
        }
        memset(clean+k,0,8);
        for(const char* p=clean;*p&&valid;){
            if(letter(*p))p=word(p);
            else if(digit(*p)||(*p=='$'&&digit(p[1]))||(*p=='.'&&digit(p[1])&&(p==clean||(!letter(p[-1])&&p[-1]!='.')))){
                p=numeric(p);
                auto q=p;
                while(*q==' '||*q=='\t')q++;
                if(((*q|32)=='a'||(*q|32)=='p')&&(q[1]|32)=='m'&&!letter(q[2])){
                    add((*q|32)=='a'?"ay":"p");add("m");p=q+2;
                }
            }else{
                if(auto q=strchr(punct,*p))add("",false,5+int(q-punct));
                if(*p=='&')add("and");
                if(*p=='%')add("percent");
                if(*p=='+')add("plus");
                if(*p=='-'&&(digit(p[1])||((p[1]=='$'||p[1]=='.')&&digit(p[2])))&&(p==clean||(!letter(p[-1])&&!digit(p[-1]))))add("minus");
                p++;
            }
        }
        if(n&&!words[n-1].mark)add("",false,6);
        return valid&&n;
    }
};
