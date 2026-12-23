// Differential growth of ONE closed separator curve in a disc. inside = warm, outside = cold.
#include <bits/stdc++.h>
using namespace std; typedef double D; struct V{D x,y;};
V operator+(V a,V b){return{a.x+b.x,a.y+b.y};} V operator-(V a,V b){return{a.x-b.x,a.y-b.y};} V operator*(V a,D s){return{a.x*s,a.y*s};}
D len(V a){return hypot(a.x,a.y);}
struct Grid{D c;int n;vector<vector<int>>b;D R;Grid(D R,D c):c(c),R(R){n=int(2*R/c)+3;b.resize(n*n);}int id(D v){return min(n-1,max(0,int((v+R)/c)+1));}void fill(const vector<V>&P){for(auto&q:b)q.clear();for(int i=0;i<(int)P.size();i++)b[id(P[i].x)*n+id(P[i].y)].push_back(i);}};
int main(int c,char**v){
  D R=atof(v[1]),g=atof(v[2]),t=atof(v[3]);int arms=atoi(v[4]);D irr=atof(v[5]);int seed=atoi(v[6]);D depth=atof(v[7]);string out=v[8];D PF=getenv("PF")?atof(getenv("PF")):1.0;D FILL=c>9?atof(v[9]):.97;
  D p=g+t,RG=getenv("RG")?atof(getenv("RG")):1.,Rin=R-g*RG-t/2,ds=.33*p;mt19937_64 rng(seed);uniform_real_distribution<D>U(-1,1);normal_distribution<D>N;
  vector<D>amp(arms),pha(arms);for(int i=0;i<arms;i++){amp[i]=1+irr*U(rng);pha[i]=irr*U(rng)*.8/arms*M_PI;}
  // fern start curve: per half sector a comb whose fingers alternate from the warm midrib and the cold midrib
  vector<V>P;D slope=depth;D r0=.36*arms*p,r1=Rin;vector<D>ta(arms),sw(arms),sl(arms),ph(arms);
  for(int i=0;i<arms;i++){ta[i]=2*M_PI*(i+.35*irr*U(rng))/arms;sw[i]=.9*irr*U(rng);sl[i]=slope*(1+irr*U(rng));ph[i]=irr*U(rng);}
  auto wrapA=[&](int i){return ta[(i%arms+arms)%arms]+2*M_PI*floor(D(i)/arms);};
  auto swirl=[&](int i,D r){D u=r/R;return sw[(i%arms+arms)%arms]*sin(M_PI*u)*u;};
  auto half=[&](int k,int side,bool up){ // warm arm k, side +1/-1 towards the neighbouring cold rib
    vector<V>q;int kk=(k%arms+arms)%arms;auto warm=[&](D r){return wrapA(k)+swirl(k,r);};auto cold=[&](D r){int o=side>0?k+1:k-1;return .5*(wrapA(k)+swirl(k,r)+wrapA(o)+swirl(o,r));};
    vector<V>pts;bool atw=false;int m=2*int((r1-r0)/(p*PF)/2+.5);for(int j=0;j<=m;j++){D rb=r0+(j+.0)*(r1-r0)/m;
      for(int e=0;e<=40;e++){D u=e/40.;D f=atw?u:1-u; /*0=warm rib,1=cold rib*/D r=rb;D w=warm(r),cc=cold(r);D arc=fabs(cc-w)*r;D mar=min(.5*p/max(arc,1e-6),.49);D ff=mar+(1-2*mar)*f;D rr=rb+sl[kk]*(ff-.5)*min(arc,16.);rr=min(max(rr,r0),r1);w=warm(rr);cc=cold(rr);D th=w+(cc-w)*ff;pts.push_back({rr*cos(th),rr*sin(th)});}
      atw=!atw;}
    if(!up)reverse(pts.begin(),pts.end());return pts;};
  for(int k=0;k<arms;k++){auto A=half(k,-1,true),B=half(k,1,false);P.insert(P.end(),A.begin(),A.end());P.insert(P.end(),B.begin(),B.end());}
  int M=0;auto resample=[&](int m){vector<V>Q;int n=P.size();D tot=0;for(int i=0;i<n;i++)tot+=len(P[(i+1)%n]-P[i]);D st=tot/m,pos=0,next=0;for(int i=0;i<n;i++){V a=P[i],b=P[(i+1)%n];D l=len(b-a);while(next<=pos+l+1e-12&&(int)Q.size()<m){Q.push_back(a+(b-a)*((next-pos)/max(l,1e-12)));next+=st;}pos+=l;}P=Q;return tot;};
  D target=M_PI*(Rin*Rin-r0*r0)/p;D L0=resample(4000);M=int(L0/ds);resample(M);if(getenv("NORELAX")){ofstream o(out);for(auto&q:P)o<<q.x<<" "<<q.y<<"\n";return 0;}
  int IT=getenv("IT")?atoi(getenv("IT")):6000,it;D L=0;int skip=int(1.7*p/ds);D rc=r0;D KG=getenv("KG")?atof(getenv("KG")):.05;vector<V>H;D Rm=Rin,GT=getenv("GT")?atof(getenv("GT")):1.;
  for(it=0;it<IT;it++){int n=P.size();Grid G(R+1,1.3*p);G.fill(P);vector<V>F(n);D al=it<IT*.8?1.:.4;D tot=0;for(int i=0;i<n;i++)tot+=len(P[(i+1)%n]-P[i]);D rest=tot/n;
    if(it%5==0||(int)H.size()!=n){H.assign(n,V{0,0});
    #pragma omp parallel for schedule(dynamic,64)
    for(int i=0;i<n;i++){V tt=P[(i+2)%n]-P[(i+n-2)%n];tt=tt*(1/(len(tt)+1e-12));V nn{tt.y,-tt.x};D gp[2];for(int s=0;s<2;s++){V d=nn*(s?1.:-1.);D best=3.2*p;D b_=P[i].x*d.x+P[i].y*d.y,q2=P[i].x*P[i].x+P[i].y*P[i].y;D dis=b_*b_-q2+(R+t/2)*(R+t/2);best=min(best,-b_+sqrt(max(0.,dis))+g*(1-RG));D rr=rc-p;D di=b_*b_-q2+rr*rr;if(di>0&&b_<0)best=min(best,-b_-sqrt(di));
        int gx=G.id(P[i].x),gy=G.id(P[i].y);for(int x=max(0,gx-3);x<=min(G.n-1,gx+3);x++)for(int y=max(0,gy-3);y<=min(G.n-1,gy+3);y++)for(int j:G.b[x*G.n+y]){int k=abs(i-j);k=min(k,n-k);if(k<3)continue;V a=P[j]-P[i],e=P[(j+1)%n]-P[j];D den=d.x*e.y-d.y*e.x;if(fabs(den)<1e-12)continue;D u=(a.x*e.y-a.y*e.x)/den,w=(a.x*d.y-a.y*d.x)/den;if(u>1e-6&&w>=-.01&&w<=1.01)best=min(best,u);}gp[s]=best;}
      // wide side pulls the wall; a gap longer than 2.2 p is the finger's own axis (tip) and counts as nominal
      int mm=max(2,int(.75*p/ds));V qa=P[(i+n-mm)%n],qb=P[(i+mm)%n];V u1=P[i]-qa,u2=qb-P[i];D cs=(u1.x*u2.x+u1.y*u2.y)/(len(u1)*len(u2)+1e-12);V dir=P[i]-(qa+qb)*.5;D net;
      if(cs<.35){int s=(dir.x*nn.x+dir.y*nn.y)>0?1:0;D o=min(gp[s]-GT*p,1.0*p);net=(s?1.:-1.)*max(-.3*p,o);}
      else{D a0=min(gp[0]-p,.8*p),a1=min(gp[1]-p,.8*p);net=(a1-a0)*.5;}
      H[i]=nn*(KG*net);}
    vector<V>H2=H;for(int i=0;i<n;i++)H[i]=(H2[i]*2.+H2[(i+1)%n]+H2[(i+n-1)%n]+H2[(i+2)%n]+H2[(i+n-2)%n])*(1/6.);}
    #pragma omp parallel for
    for(int i=0;i<n;i++){V a=P[(i+n-1)%n],b=P[(i+1)%n],a2=P[(i+n-2)%n],b2=P[(i+2)%n],q=P[i];V f=(((a+b)*4.-(a2+b2))*(1/6.)-q)*.30+H[i];
      for(V o:{a,b}){V d=q-o;D l=len(d)+1e-12;f=f+d*(.25*(rest-l)/l);}
      int gx=G.id(q.x),gy=G.id(q.y);V s1{0,0};
      for(int x=max(0,gx-1);x<=min(G.n-1,gx+1);x++)for(int y=max(0,gy-1);y<=min(G.n-1,gy+1);y++)for(int j:G.b[x*G.n+y]){int s=abs(i-j);s=min(s,n-s);if(s<=skip)continue;V d=q-P[j];D l=len(d)+1e-12;D h=1.0*p;if(l<h){D w=(h-l)/h;s1=s1+d*(1/l*w*p*.30);}}
      f=f+s1;D r=len(q);if(r>Rin)f=f-q*((r-Rin)/r*.9);if(r<rc)f=f+q*((rc-r)/r*.9);f=f*al;D m=len(f);if(m>.06*p)f=f*(.06*p/m);F[i]=f;}
    for(int i=0;i<n;i++)P[i]=P[i]+F[i];
    if(it%10==0){D T=0;int n=P.size();for(int i=0;i<n;i++)T+=len(P[(i+1)%n]-P[i]);M=int(T/ds);resample(M);}}
  L=resample(M);int relax=0;ofstream o(out);for(auto&q:P)o<<q.x<<" "<<q.y<<"\n";
  // self-intersection check
  int n=P.size(),X=0;auto cr=[](V a,V b){return a.x*b.y-a.y*b.x;};
  #pragma omp parallel for reduction(+:X)
  for(int i=0;i<n;i++)for(int j=i+2;j<n;j++){if(i==0&&j==n-1)continue;V a=P[i],b=P[(i+1)%n],e=P[j],f=P[(j+1)%n];if(fabs(a.x-e.x)>3*ds||fabs(a.y-e.y)>3*ds)continue;if(cr(b-a,e-a)*cr(b-a,f-a)<0&&cr(f-e,a-e)*cr(f-e,b-e)<0)X++;}
  // gaps by normal rays, both sides
  vector<D>gi,go;D area=0;for(int i=0;i<n;i++)area+=.5*cr(P[i],P[(i+1)%n]);
  #pragma omp parallel for
  for(int i=0;i<n;i++){V tt=P[(i+1)%n]-P[(i+n-1)%n];tt=tt*(1/len(tt));V nn{tt.y,-tt.x};if(area<0)nn=nn*-1.;for(int s:{-1,1}){V d=nn*D(s);D best=1e9;D b_=P[i].x*d.x+P[i].y*d.y,cc=P[i].x*P[i].x+P[i].y*P[i].y-R*R;if(s>0)best=-b_+sqrt(b_*b_-cc)+t/2;
      for(int j=0;j<n;j++){int k=abs(i-j);k=min(k,n-k);if(k<2)continue;V a=P[j]-P[i],e=P[(j+1)%n]-P[j];if(fabs(a.x)>12||fabs(a.y)>12)continue;D den=cr(d,e);if(fabs(den)<1e-12)continue;D u=cr(a,e)/den,w=cr(a,d)/den;if(u>1e-6&&w>=0&&w<=1)best=min(best,u);}
      #pragma omp critical
      (s<0?gi:go).push_back(best-t);}}
  auto rep=[&](vector<D>&q,const char*nm){sort(q.begin(),q.end());int in=0;D m=q[q.size()/2];for(D x:q)in+=fabs(x-m)<=.15*m;printf("%s gap p5 %.2f p50 %.2f p95 %.2f within15%% %.0f%%  ",nm,q[q.size()/20],m,q[q.size()*19/20],100.*in/q.size());};
  printf("it %d relax@%d nodes %d L/target %.3f crossings %d warm area share %.3f\n",it,relax,n,L/target,X,fabs(area)/(M_PI*R*R));rep(gi,"warm");rep(go,"cold");puts("");
}
