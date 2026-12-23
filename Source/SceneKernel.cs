namespace FrameTwins
{
    // One work group per 12x8 RGB sample. Only the 10x6 interior participates.
    // Keep reductions, signed mean shifts and thresholds in integer arithmetic.
    // Exactly the same two 60-bit motion masks, two edge masks, counts and
    // mean colours as Describe, in little-endian .scene order.
    internal static class SceneKernel
    {
        internal const string Source = @"
inline uint dist3(int3 a) {
 uint3 b=abs(a);
 return max(b.x,max(b.y,b.z));
}
inline int3 getpix(__global const uchar *p, int j) {
 return convert_int3(vload3(j,p));
}

__attribute__((reqd_work_group_size(64,1,1)))
__kernel void describe(__global const uchar* allpix,__global const uchar* history,__global uchar* dst) {
 uint fr=get_group_id(0), j=get_local_id(0),age=history[fr];
 __global const uchar* now=allpix+288*fr;
 __global const uchar* last=age?now-288:now;
 __global const uchar* earlier=now-288*age;
 __local int4 n[64],p[64],o[64];
 __local uint4 w[64];
 int px=13+j+2*(j/10);
 int3 v=(int3)(0),f=(int3)(0),s=(int3)(0);
 uint edgeX=0,edgeY=0;
 if(j<60){
  v=getpix(now,px);f=getpix(last,px);s=getpix(earlier,px);
  edgeX=dist3(v-getpix(now,px-1));edgeY=dist3(v-getpix(now,px-12));
 }
 n[j]=(int4)(v,0);p[j]=(int4)(f,0);o[j]=(int4)(s,0);
 barrier(CLK_LOCAL_MEM_FENCE);
 for(uint t=32;t>0;t>>=1){
  if(j<t){n[j]+=n[j+t];p[j]+=p[j+t];o[j]+=o[j+t];}
  barrier(CLK_LOCAL_MEM_FENCE);
 }
 int3 fast=(n[0].xyz-p[0].xyz)/60, slow=(n[0].xyz-o[0].xyz)/60;
 uint4 d=j<60?(uint4)(dist3(v-f-fast),dist3(v-s-slow),edgeX,edgeY):(uint4)(0);
 w[j]=d;
 barrier(CLK_LOCAL_MEM_FENCE);
 for(uint t=32;t>0;t>>=1){
  if(j<t)w[j]=max(w[j],w[j+t]);
  barrier(CLK_LOCAL_MEM_FENCE);
 }
 uint4 cutoff=max(w[0]/5u,(uint4)(5,5,7,7));
 barrier(CLK_LOCAL_MEM_FENCE);
 w[j]=as_uint4(d>=cutoff)&(uint4)(1u<<(j&31u));
 barrier(CLK_LOCAL_MEM_FENCE);
 for(uint t=16;t>0;t>>=1) {
  if((j&31u)<t)w[j]|=w[j+t];
  barrier(CLK_LOCAL_MEM_FENCE);
 }
 if(!j) {
  uint4 lo=w[0],hi=w[32];
  __global uchar *target=dst+fr*38;
  vstore16(as_uchar16((uint4)(lo.x,hi.x,lo.y,hi.y)),0,target);
  vstore16(as_uchar16((uint4)(lo.z,hi.z,lo.w,hi.w)),1,target);
  uint4 ct=popcount(lo)+popcount(hi);
  target[32]=(uchar)ct.x;target[33]=(uchar)ct.y;target[34]=(uchar)(ct.z+ct.w);
  vstore3(convert_uchar3(n[0].xyz/60),0,target+35);
 }
}
";
    }
}
