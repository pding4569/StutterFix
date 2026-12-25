// 화면 전체를 덮는 삼각형(정점 번호만으로). 컴파일: vs_4_0
float4 main(uint i:SV_VertexID) : SV_Position { return float4(i==1?3:-1,i==2?-3:1,0,1); }
