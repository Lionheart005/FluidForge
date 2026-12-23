# stack a 2D mesh along z with a helical twist -> 3D hex/prism mesh (msh 2.2) with 3 volumes + named patches
import sys,math
src,dst,L,tw,N=sys.argv[1],sys.argv[2],float(sys.argv[3]),math.radians(float(sys.argv[4])),int(sys.argv[5])
it=iter(open(src)); nodes={};el=[]
for l in it:
    if l.startswith("$Nodes"):
        for _ in range(int(next(it))): a=next(it).split(); nodes[int(a[0])]=(float(a[1]),float(a[2]))
    if l.startswith("$Elements"):
        for _ in range(int(next(it))):
            a=list(map(int,next(it).split()))
            if a[1] in(2,3): el.append((a[3],a[3+a[2]:]))
used=sorted({x for _,e in el for x in e}); ix={x:i for i,x in enumerate(used)}; n=len(used)
edges={}
for r,e in el:
    for i in range(len(e)): k=tuple(sorted((e[i],e[(i+1)%len(e)]))); edges.setdefault(k,[]).append(r)
o=open(dst,"w"); o.write('$MeshFormat\n2.2 0 8\n$EndMeshFormat\n$PhysicalNames\n10\n3 1 "cold"\n3 2 "solid"\n3 3 "warm"\n')
for i,s in enumerate(["cold_z0","solid_z0","warm_z0","cold_z1","solid_z1","warm_z1","shell_side"]): o.write(f'2 {11+i} "{s}"\n')
o.write(f"$EndPhysicalNames\n$Nodes\n{n*(N+1)}\n")
for k in range(N+1):
    z=L*k/N;c,s=math.cos(tw*k/N),math.sin(tw*k/N)
    o.write("".join(f"{k*n+i+1} {(nodes[x][0]*c-nodes[x][1]*s)/1e3:.8g} {(nodes[x][0]*s+nodes[x][1]*c)/1e3:.8g} {z/1e3:.8g}\n" for i,x in enumerate(used)))
be=[(k,v) for k,v in edges.items() if len(v)==1]
o.write(f"$EndNodes\n$Elements\n{len(el)*(N+2)+len(be)*N}\n"); q=0
for k,b in((0,11),(N,14)):
    for r,e in el: q+=1;o.write(f"{q} {2 if len(e)==3 else 3} 2 {b+r-1} {b+r-1} "+" ".join(str(k*n+ix[x]+1) for x in e)+"\n")
for (a,b),r in be:
    a,b=ix[a]+1,ix[b]+1
    for k in range(N): q+=1;o.write(f"{q} 3 2 17 17 {k*n+a} {k*n+b} {k*n+n+b} {k*n+n+a}\n")
for r,e in el:
    v=[ix[x]+1 for x in e];ty=6 if len(v)==3 else 5
    for k in range(N): q+=1;o.write(f"{q} {ty} 2 {r} {r} "+" ".join(str(k*n+x) for x in v)+" "+" ".join(str(k*n+n+x) for x in v)+"\n")
o.write("$EndElements\n"); print("2D cells",len(el),"tri",sum(len(e)==3 for _,e in el),"3D cells",len(el)*N, "per region",[sum(r==i for r,_ in el)*N for i in(1,2,3)])
