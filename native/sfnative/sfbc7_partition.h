// StutterFix's BC7 two-subset fitter. Shared C/ISPC source keeps operation order identical.
// Format data: Microsoft D3D11 BC7 specification (row-major texels, bit 0 = texel 0).
// SFU is uniform in ISPC and empty in C; SF_SQRT/SF_FLOOR/SF_ABS map to each language.
#ifndef SF_BC7_PARTITION_GATE
#define SF_BC7_PARTITION_GATE 64
#endif
#ifndef SF_BC7_PARTITION_CANDIDATES
#define SF_BC7_PARTITION_CANDIDATES 4
#endif
static const SFU int P2[64] = {
    0xCCCC,0x8888,0xEEEE,0xECC8,0xC880,0xFEEC,0xFEC8,0xEC80,0xC800,0xFFEC,0xFE80,0xE800,0xFFE8,0xFF00,0xFFF0,0xF000,
    0xF710,0x008E,0x7100,0x08CE,0x008C,0x7310,0x3100,0x8CCE,0x088C,0x3110,0x6666,0x366C,0x17E8,0x0FF0,0x718E,0x399C,
    0xAAAA,0xF0F0,0x5A5A,0x33CC,0x3C3C,0x55AA,0x9696,0xA55A,0x73CE,0x13C8,0x324C,0x3BDC,0x6996,0xC33C,0x9966,0x0660,
    0x0272,0x04E4,0x4E40,0x2720,0xC936,0x936C,0x39C6,0x639C,0x9336,0x9CC6,0x817E,0xE718,0xCCF0,0x0FCC,0x7744,0xEE22
};
static const SFU int A2[64] = {
    15,15,15,15,15,15,15,15,15,15,15,15,15,15,15,15,15,2,8,2,2,8,8,15,2,8,2,2,8,8,2,2,
    15,15,6,8,2,8,15,15,2,8,2,2,2,15,15,6,6,2,6,8,15,15,2,2,15,15,15,15,15,2,2,15
};
static int part_weight(SFU int ib, int k) { return ib == 3 ? (k * 64 + 3) / 7 : (k * 64 + 1) / 3; }
static int part_expand(int q, int p, SFU int eb)
{
    int v = (q << 1) | p;
    return eb == 7 ? v : (v << (7 - eb)) | (v >> (2 * eb - 6));
}
static float part_length(const float v[4], SFU int nc)
{
    float x = v[0]*v[0] + v[1]*v[1] + v[2]*v[2];
    if (nc == 4) x += v[3]*v[3];
    return SF_SQRT(x);
}
// Rank all 64 partitions by distance from each subset's approximate principal axis.
// Integer sufficient statistics are exact. Only one subset is accumulated; the other is subtracted.
static void part_rank(const int px[16][4], SFU int nc, int ranked[8], SFU int count)
{
    int sums[4], products[4][4], total[4], totalprod[4][4];
    for (SFU int c=0;c<4;c++) { total[c]=0; for(SFU int d=0;d<4;d++) totalprod[c][d]=0; }
    for (SFU int i=0;i<16;i++) for(SFU int c=0;c<nc;c++) {
        total[c]+=px[i][c]; for(SFU int d=c;d<nc;d++) totalprod[c][d]+=px[i][c]*px[i][d];
    }
    float scores[8]; for(SFU int r=0;r<8;r++) { scores[r]=1e30f; ranked[r]=0; }
    for(SFU int p=0;p<64;p++) {
        SFU int n=0;
        for(SFU int c=0;c<4;c++) { sums[c]=0; for(SFU int d=0;d<4;d++) products[c][d]=0; }
        for(SFU int i=0;i<16;i++) if((P2[p]>>i)&1) {
            n++; for(SFU int c=0;c<nc;c++) { sums[c]+=px[i][c]; for(SFU int d=c;d<nc;d++) products[c][d]+=px[i][c]*px[i][d]; }
        }
        float score=0;
        for(SFU int s=0;s<2;s++) {
            SFU int ns=s==0?n:16-n;
            float cov[4][4], ax[4];
            for(SFU int c=0;c<4;c++) { ax[c]=0; for(SFU int d=0;d<4;d++) cov[c][d]=0; }
            for(SFU int c=0;c<nc;c++) for(SFU int d=c;d<nc;d++) {
                int a=s==0?sums[c]:total[c]-sums[c], b=s==0?sums[d]:total[d]-sums[d];
                int ab=s==0?products[c][d]:totalprod[c][d]-products[c][d];
                float v=(float)ab-(float)(a*b)/(float)ns;
                cov[c][d]=v; cov[d][c]=v;
            }
            int mc=0; for(SFU int c=1;c<nc;c++) if(cov[c][c]>cov[mc][mc]) mc=c;
            for(SFU int c=0;c<nc;c++) ax[c]=cov[mc][c];
            for(SFU int it=0;it<2;it++) {
                float v[4]; for(SFU int c=0;c<4;c++) v[c]=0;
                for(SFU int c=0;c<nc;c++) for(SFU int d=0;d<nc;d++) v[c]+=cov[c][d]*ax[d];
                float l=part_length(v,nc);
                if(l>1e-6f) for(SFU int c=0;c<nc;c++) ax[c]=v[c]/l;
            }
            float den=0, num=0, trace=0;
            for(SFU int c=0;c<nc;c++) { den+=ax[c]*ax[c]; trace+=cov[c][c]; for(SFU int d=0;d<nc;d++) num+=ax[c]*cov[c][d]*ax[d]; }
            float residual=trace-(den>1e-6f?num/den:0);
            score+=residual>0?residual:0;
        }
        // Stable insertion, lower partition number wins ties.
        for(SFU int r=0;r<count;r++) if(score<scores[r]) {
            float t=scores[r]; scores[r]=score; score=t;
            int old=ranked[r]; ranked[r]=p; // p is uniform, carry the displaced ID separately below
            for(SFU int j=r+1;j<count;j++) { float f=scores[j]; scores[j]=score; score=f; int id=ranked[j]; ranked[j]=old; old=id; }
            break;
        }
    }
}
// Quantize each endpoint's p-bit (mode 1 shares it across both endpoints).
static void part_quant(const float fe[2][4], SFU int mode, int q[2][4], int pb[2])
{
    SFU int nc=mode==7?4:3, eb=mode==1?6:mode==3?7:5;
    SFU int mx=(1<<eb)-1;
    float errors[2][2]; int qs[2][2][4];
    for(SFU int e=0;e<2;e++) for(SFU int p=0;p<2;p++) {
        errors[e][p]=0;
        for(SFU int c=0;c<nc;c++) {
            int v=(int)SF_FLOOR((fe[e][c]*((float)((1<<(eb+1))-1)/255.0f)-p)*0.5f+0.5f);
            v=v<0?0:v>mx?mx:v; qs[e][p][c]=v;
            float d=(float)part_expand(v,p,eb)-fe[e][c]; errors[e][p]+=(c==3?8.0f:1.0f)*d*d;
        }
    }
    int shared=(errors[0][1]+errors[1][1])<(errors[0][0]+errors[1][0])?1:0;
    for(SFU int e=0;e<2;e++) { pb[e]=mode==1?shared:(errors[e][1]<errors[e][0]?1:0); for(SFU int c=0;c<nc;c++) q[e][c]=qs[e][pb[e]][c]; }
}
static int part_subset(const int px[16][4], int mask, SFU int mode, int q[2][4], int pb[2], int idx[16])
{
    SFU int nc=mode==7?4:3, eb=mode==1?6:mode==3?7:5, ib=mode==1?3:2;
    SFU int ni=1<<ib;
    float mean[4], cov[4][4], ax[4]; int ns=0;
    for(SFU int c=0;c<4;c++) { mean[c]=0; ax[c]=0; for(SFU int d=0;d<4;d++) cov[c][d]=0; }
    for(SFU int i=0;i<16;i++) if((mask>>i)&1) { ns++; for(SFU int c=0;c<nc;c++) mean[c]+=px[i][c]; }
    for(SFU int c=0;c<nc;c++) mean[c]/=(float)ns;
    for(SFU int i=0;i<16;i++) if((mask>>i)&1) {
        float d[4]; for(SFU int c=0;c<nc;c++) d[c]=(float)px[i][c]-mean[c];
        for(SFU int c=0;c<nc;c++) for(SFU int b=0;b<nc;b++) cov[c][b]+=d[c]*d[b];
    }
    int mc=0; for(SFU int c=1;c<nc;c++) if(cov[c][c]>cov[mc][mc]) mc=c;
    for(SFU int c=0;c<nc;c++) ax[c]=cov[mc][c];
    int live=1;
    for(SFU int it=0;it<8;it++) if(live) {
        float v[4]; for(SFU int c=0;c<4;c++) v[c]=0;
        for(SFU int c=0;c<nc;c++) for(SFU int d=0;d<nc;d++) v[c]+=cov[c][d]*ax[d];
        float l=part_length(v,nc); if(l<1e-6f) live=0;
        else for(SFU int c=0;c<nc;c++) ax[c]=v[c]/l;
    }
    float l=part_length(ax,nc);
    for(SFU int c=0;c<nc;c++) ax[c]=l<1e-6f?(nc==4?0.5f:0.57735f):ax[c]/l;
    float tmin=1e30f, tmax=-1e30f;
    for(SFU int i=0;i<16;i++) if((mask>>i)&1) { float t=0; for(SFU int c=0;c<nc;c++) t+=((float)px[i][c]-mean[c])*ax[c]; if(t<tmin)tmin=t; if(t>tmax)tmax=t; }
    float fe[2][4];
    for(SFU int c=0;c<nc;c++) { fe[0][c]=mean[c]+tmin*ax[c]; fe[1][c]=mean[c]+tmax*ax[c]; }
    int best=-1; live=1;
    for(SFU int it=0;it<3;it++) if(live) {
        for(SFU int e=0;e<2;e++) for(SFU int c=0;c<nc;c++) fe[e][c]=fe[e][c]<0?0:fe[e][c]>255?255:fe[e][c];
        int tq[2][4], tp[2], ti[16], pal[8][4]; part_quant(fe,mode,tq,tp);
        for(SFU int k=0;k<ni;k++) for(SFU int c=0;c<nc;c++) { SFU int w=mode==1?(k*64+3)/7:(k*64+1)/3; pal[k][c]=((64-w)*part_expand(tq[0][c],tp[0],eb)+w*part_expand(tq[1][c],tp[1],eb)+32)>>6; }
        int err=0;
        for(SFU int i=0;i<16;i++) if((mask>>i)&1) {
            int be=-1, bi=0;
            for(SFU int k=0;k<ni;k++) { int e=0; for(SFU int c=0;c<nc;c++) {int d=px[i][c]-pal[k][c]; e+=d*d;} if(be<0||e<be){be=e;bi=k;} }
            ti[i]=bi; err+=be;
        }
        if(best<0||err<best) {
            best=err; for(SFU int e=0;e<2;e++) {pb[e]=tp[e];for(SFU int c=0;c<nc;c++)q[e][c]=tq[e][c];}
            for(SFU int i=0;i<16;i++) if((mask>>i)&1)idx[i]=ti[i];
        } else live=0;
        if(err==0||it==2)live=0;
        if(live) {
            float aa=0,ab=0,bb=0,sa[4],sb[4]; for(SFU int c=0;c<4;c++){sa[c]=0;sb[c]=0;}
            for(SFU int i=0;i<16;i++) if((mask>>i)&1) { float w=(float)part_weight(ib,ti[i])/64.0f; float a=1-w; aa+=a*a;ab+=a*w;bb+=w*w;for(SFU int c=0;c<nc;c++){sa[c]+=a*px[i][c];sb[c]+=w*px[i][c];} }
            float det=aa*bb-ab*ab;
            if(SF_ABS(det)<1e-6f)live=0;
            else for(SFU int c=0;c<nc;c++){fe[0][c]=(sa[c]*bb-sb[c]*ab)/det;fe[1][c]=(sb[c]*aa-sa[c]*ab)/det;}
        }
    }
    return best;
}
// Fit and normalize anchors. q is subset-major, then endpoint-major, channel last.
static int part_fit(const int px[16][4], SFU int mode, int part, int q[2][2][4], int pb[2][2], int idx[16], int dec[16][4])
{
    SFU int nc=mode==7?4:3, eb=mode==1?6:mode==3?7:5, ib=mode==1?3:2;
    int mask=P2[part], err=0;
    for(SFU int s=0;s<2;s++) {
        int sm=s==0?(mask^65535):mask;
        err+=part_subset(px,sm,mode,q[s],pb[s],idx);
        int anc=s==0?0:A2[part];
        if(idx[anc]>=(1<<(ib-1))) {
            for(SFU int c=0;c<nc;c++){int t=q[s][0][c];q[s][0][c]=q[s][1][c];q[s][1][c]=t;}
            int t=pb[s][0];pb[s][0]=pb[s][1];pb[s][1]=t;
            for(SFU int i=0;i<16;i++)if((sm>>i)&1)idx[i]=(1<<ib)-1-idx[i];
        }
    }
    for(SFU int i=0;i<16;i++) {
        int s=(mask>>i)&1,w=part_weight(ib,idx[i]);
        for(SFU int c=0;c<nc;c++)dec[i][c]=((64-w)*part_expand(q[s][0][c],pb[s][0],eb)+w*part_expand(q[s][1][c],pb[s][1],eb)+32)>>6;
        if(nc==3)dec[i][3]=255;
    }
    return err;
}
static SF_I64 part_visible_error(const int px[16][4], const int dec[16][4])
{
    SF_I64 se=0;
    for(SFU int i=0;i<16;i++) {
        for(SFU int c=0;c<3;c++){SF_I64 d=(SF_I64)(px[i][c]*px[i][3]-dec[i][c]*dec[i][3]);se+=d*d;}
        SF_I64 d=px[i][3]-dec[i][3];se+=d*d*65025;
    }
    return se;
}
