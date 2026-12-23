// Developed laminar flow + balanced counterflow heat transfer on the real cross-section, helical (twisted) metric.
// helical coordinates: d/dz -> -tau d/dphi, so div grad = lap2D + tau^2 d2/dphi2 ; axial-driven flow model w along the helix.
#include <bits/stdc++.h>
using namespace std;typedef double D;
int main(int c,char**v){D BX=c>9?atof(v[9]):0,BY=c>10?atof(v[10]):0;string f=v[1];D R=atof(v[2]),t=atof(v[3]),L=atof(v[4]),Q=atof(v[5])/3600,tw=atof(v[6])*M_PI/180,h=atof(v[7]),rodR=atof(v[8]);// mm
 vector<array<D,2>>P;{ifstream i(f);D x,y;while(i>>x>>y)P.push_back({x,y});}
 int N=int(2*(R+1)/h)+1;D o=-(R+1);auto id=[&](int i,int j){return i*N+j;};
 vector<signed char>k(N*N,-1);vector<float>d(N*N,99);int n=P.size();
 #pragma omp parallel for schedule(dynamic,8)
 for(int i=0;i<N;i++)for(int j=0;j<N;j++){D x=o+i*h,y=o+j*h,r=hypot(x,y);if(r>R||r<rodR)continue;if(BX>0&&(fabs(x)>BX||fabs(y)>BY))continue;bool in=false;D b=1e9;for(int a=0,q=n-1;a<n;q=a++){D xa=P[a][0],ya=P[a][1],xb=P[q][0],yb=P[q][1];if((ya>y)!=(yb>y)&&x<(xb-xa)*(y-ya)/(yb-ya)+xa)in=!in;D ex=xb-xa,ey=yb-ya,u=((x-xa)*ex+(y-ya)*ey)/(ex*ex+ey*ey+1e-15);u=min(1.,max(0.,u));D dx=x-xa-u*ex,dy=y-ya-u*ey;b=min(b,dx*dx+dy*dy);}k[id(i,j)]=sqrt(b)<t/2?2:(in?0:1);}
 D tau=tw/L;D rho=1.25,nu=1.4e-5,kf=.0247,cp=1006,kw=.2;
 // operator with tensor K = I + tau^2 (phi)(phi)^T r^2 ; discretised with 5-point + cross terms (explicit, SOR-lagged)
 auto Kxx=[&](D x,D y){return 1+tau*tau*y*y;};auto Kyy=[&](D x,D y){return 1+tau*tau*x*x;};auto Kxy=[&](D x,D y){return -tau*tau*x*y;};
 vector<D>w(N*N,0.);D om=1.9;
 auto cross=[&](vector<D>&T,int i,int j,D x,D y,auto ok){D s=0;if(ok(i+1,j+1)&&ok(i-1,j-1)&&ok(i+1,j-1)&&ok(i-1,j+1))s=2*Kxy(x,y)*(T[id(i+1,j+1)]+T[id(i-1,j-1)]-T[id(i+1,j-1)]-T[id(i-1,j+1)])/4;return s;};
 for(int it=0;it<1000;it++)for(int col=0;col<2;col++){
 #pragma omp parallel for
 for(int i=1;i<N-1;i++)for(int j=1+((i+col)&1);j<N-1;j+=2){int q=id(i,j);if(k[q]!=0&&k[q]!=1)continue;D x=o+i*h,y=o+j*h,a=Kxx(x,y),b=Kyy(x,y);D s=0,dg=0;int nb[4]={id(i+1,j),id(i-1,j),id(i,j+1),id(i,j-1)};for(int e=0;e<4;e++){D K=e<2?a:b;if(k[nb[e]]==k[q]){s+=K*w[nb[e]];dg+=K;}else dg+=2*K;}auto ok=[&](int,int){return true;};s+=cross(w,i,j,x,y,ok);w[q]+=om*((s+h*h/(1+tau*tau*(x*x+y*y)))/dg-w[q])*.95;}}
 // mean axial flow per phase; pressure gradient G so that sum w = Q  (w in mm^2 units * G/mu)
 D F[2]={0,0},A[2]={0,0},wm=0;for(int q=0;q<N*N;q++)if(k[q]==0||k[q]==1){F[k[q]]+=w[q]*h*h;A[k[q]]+=h*h;}
 D dp[2],V[2];for(int e=0;e<2;e++){D G=Q/(F[e]*1e-12)*rho*nu;/*Pa/m*/dp[e]=G*L*1e-3;V[e]=Q/(A[e]*1e-6);for(int q=0;q<N*N;q++)if(k[q]==e)w[q]*=G/(rho*nu)*1e-6;}
 // thermal: kf lap T = +-rho cp w beta ; beta=1 K/m
 vector<D>T(N*N,0.),S(N*N,0.);D sm=0,ne=0;for(int q=0;q<N*N;q++){if(k[q]==0)S[q]=rho*cp*w[q]*1e-6;else if(k[q]==1)S[q]=-rho*cp*w[q]*1e-6;sm+=S[q];}
 for(int q=0;q<N*N;q++)if(k[q]==0)T[q]=1;
 auto kk=[&](int q){return k[q]<0?0.:(k[q]==2?kw:kf);};
 D pe=0;int it;for(it=0;it<40000;it++){for(int col=0;col<2;col++){
 #pragma omp parallel for
 for(int i=1;i<N-1;i++)for(int j=1+((i+col)&1);j<N-1;j+=2){int q=id(i,j);if(k[q]<0)continue;D x=o+i*h,y=o+j*h;D s=0,dg=0;int nb[4]={id(i+1,j),id(i-1,j),id(i,j+1),id(i,j-1)};D kq=kk(q);for(int e=0;e<4;e++){D kn=kk(nb[e]);if(kn==0)continue;D K=(e<2?Kxx(x,y):Kyy(x,y))*2*kq*kn/(kq+kn);s+=K*T[nb[e]];dg+=K;}if(dg==0)continue;auto ok=[&](int a,int b){return k[id(a,b)]==k[q];};s+=kq*cross(T,i,j,x,y,ok);T[q]+=1.96*((s+S[q]*h*h)/dg-T[q]);}}
  if(it%500==499){D B[2]={0,0},W[2]={0,0};for(int q=0;q<N*N;q++)if(k[q]==0||k[q]==1){B[k[q]]+=w[q]*T[q];W[k[q]]+=w[q];}D e=B[0]/W[0]-B[1]/W[1];if(fabs(e-pe)<2e-4*fabs(e)){pe=e;break;}pe=e;}}
 // signs: source for warm must be positive heat release -> warm hotter. dT = |pe| K per 1 K/m
 D bl=L*1e-3;D eps=bl/(bl+fabs(pe));
 // exterior share of flow by local speed
 D fast=0,tot=0;for(int q=0;q<N*N;q++)if(k[q]==0||k[q]==1){tot+=w[q];if(w[q]>2.2*V[k[q]])fast+=w[q];}
 printf("%s twist %3.0f: V %.2f/%.2f m/s  dp warm %.1f cold %.1f Pa  recovery %.1f%%  flow>2.2Vmean %.0f%%  areas %.0f/%.0f mm2 it %d\n",f.c_str(),tw*180/M_PI,V[0],V[1],dp[0],dp[1],100*eps,100*fast/tot,A[0],A[1],it);}
