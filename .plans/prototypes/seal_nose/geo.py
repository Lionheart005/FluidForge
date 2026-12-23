import sys,math
P=[tuple(map(float,l.split())) for l in open(sys.argv[1])]; h=float(sys.argv[3]); t=.8; R=53.5; rod=float(sys.argv[4]); P=[P[i] for i in range(len(P)) if math.dist(P[i],P[i-1])>.2]
n=len(P);print('nodes',n,'min spacing',min(math.dist(P[i],P[i-1]) for i in range(n)))
A=sum(P[i][0]*P[(i+1)%n][1]-P[(i+1)%n][0]*P[i][1] for i in range(n))/2
if A<0: P=P[::-1]
def off(d):
    o=[]
    for i in range(n):
        a=P[i-1];b=P[(i+1)%n];tx,ty=b[0]-a[0],b[1]-a[1];l=math.hypot(tx,ty);o.append((P[i][0]+ty/l*d,P[i][1]-tx/l*d))
    return o
def circ(r,m): return [(r*math.cos(2*math.pi*k/m),r*math.sin(2*math.pi*k/m)) for k in range(m)]
def nx(L):
    m=len(L);b={};c=0;bad=set()
    for i,(x,y) in enumerate(L): b.setdefault((int(x//1.5),int(y//1.5)),[]).append(i)
    cr=lambda a,p,q:(p[0]-a[0])*(q[1]-a[1])-(p[1]-a[1])*(q[0]-a[0])
    for i in range(m):
        x,y=L[i];p,q=L[i],L[(i+1)%m]
        for u in(-1,0,1):
            for v in(-1,0,1):
                for j in b.get((int(x//1.5)+u,int(y//1.5)+v),[]):
                    if j<=i+1 or (i==0 and j==m-1): continue
                    r,w=L[j],L[(j+1)%m]
                    if cr(p,q,r)*cr(p,q,w)<0 and cr(r,w,p)*cr(r,w,q)<0: bad|={i,j}
    return bad
for it in range(200):
    B=nx(off(t/2))|nx(off(-t/2))
    if not B: break
    S={(i+k)%n for i in B for k in range(-6,8)}
    Q=list(P)
    for i in S: a,b=P[i-1],P[(i+1)%n]; Q[i]=((a[0]+2*P[i][0]+b[0])/4,(a[1]+2*P[i][1]+b[1])/4)
    P=Q
print("smoothing passes",it,"remaining crossings",len(B))
loops=[circ(R,420),off(t/2),off(-t/2),circ(rod,32)]
f=open(sys.argv[2],"w");f.write(f"h={h};\n");p=0;ls=[]
for L in loops:
    s=p+1
    for x,y in L: p+=1;f.write(f"Point({p})={{{x:.5f},{y:.5f},0,h}};\n")
    for k in range(len(L)): f.write(f"Line({s+k})={{{s+k},{s+(k+1)%len(L)}}};\n")
    ls.append(s);f.write(f"Curve Loop({len(ls)})={{{s}:{p}}};\n")
f.write('Plane Surface(1)={1,2};Plane Surface(2)={2,3};Plane Surface(3)={3,4};\nPhysical Surface("cold",1)={1};Physical Surface("solid",2)={2};Physical Surface("warm",3)={3};\n')
f.write("Mesh.Algorithm=6;Mesh.RecombineAll=1;Mesh.RecombinationAlgorithm=1;Mesh.MeshSizeExtendFromBoundary=1;Mesh.MshFileVersion=2.2;\n")
