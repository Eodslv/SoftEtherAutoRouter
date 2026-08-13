# SoftEther Auto Router MVP

> **개인용으로 GPT를 사용하여 만들었으며 다른 환경에서 작동하지 않을 수 있습니다.**

Windows 10/11 x64에서 기존 SoftEther VPN Client 위에 동작하는 WinForms MVP입니다.

## 포함된 기능

- VPN Gate 공식 CSV 목록 조회, 국가/Ping/속도 필터, 점수·Ping 정렬
- 실패 횟수 기록 및 설정 파일 기반 Favorite/Blacklist 상태 저장 (시간제 임시 제외 없음)
- `vpncmd`로 SoftEther VPN Client 계정 생성·연결·해제·상태 제어
- 도메인 host route와 선택 EXE별 WFP split tunneling
- 선택 앱의 직접 IPv6 연결 차단
- 연결 후 DNS 조회·공인 IP·VPN 어댑터·route 검증
- 연결 중 1시간마다 SoftEther 세션·실제 Windows route·앱 WFP 상태 재검증
- 정기 점검 실패 시 15초 후 한 번 재확인하고, 계속 실패하면 현재 서버를 건너뛰어 자동 failover
- 트레이 모드, 정상 종료 시 연결 해제
- 비정상 종료 후 이전 실행에서 남은 Auto Router route 자동 정리
- 선택적으로 지정한 검증 URL의 404 판정 후 다음 서버로 failover
- WebRTC/DNS 암호화 상태를 과장하지 않고 경고로 표시

## 빌드

```powershell
dotnet publish .\SoftEtherAutoRouter\SoftEtherAutoRouter.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true
```

출력 파일:

`SoftEtherAutoRouter\bin\Release\net8.0-windows\win-x64\publish\SoftEtherAutoRouter.exe`

관리자 권한으로 실행해야 route 추가가 가능합니다. SoftEther VPN Client와 VPN Adapter가 먼저 설치되어 있어야 하며 `vpncmd.exe`는 기본 설치 경로 또는 PATH에서 자동 검색합니다.

## Split Tunnel 동작

터널 규칙이 모두 비어 있을 때만 전체 VPN입니다. 도메인은 SoftEther 어댑터의 host route로, 앱은 WFP 연결 리디렉션으로 VPN에 보냅니다. 앱 규칙이 있더라도 일반 인터넷은 물리 기본 경로를 유지합니다. 실행 중이던 앱의 기존 소켓에는 적용되지 않으므로 VPN 연결 후 대상 앱을 다시 시작해야 합니다.

앱 분리는 Windscribe의 Microsoft 서명 WFP callout 드라이버를 내장하여 사용합니다. 정책은 동적 WFP 세션이라 프로그램 비정상 종료 시 자동 제거되며, 앱 분리 준비에 실패하면 전체 VPN으로 조용히 전환하지 않고 해당 서버 연결을 실패 처리합니다.

`*.example.com`은 기준 도메인을 resolve하는 방식이라 모든 CDN 하위 도메인을 자동 발견하지는 않습니다. 현재 MVP는 기존 DNS를 DoH로 바꾸지 않으며 Whale WebRTC는 companion extension 없이 상태 경고 단계입니다.

등록한 일반 도메인은 VPN host route 대상으로만 사용합니다. HTTP 404/정상 응답 검사는 테스트용 `melonbooks.co.jp`가 등록되어 있을 때만 수행하며, 다른 등록 도메인의 HTTP 응답은 서버 판정에 사용하지 않습니다.

정기 점검은 VPN 연결 성공 1시간 뒤부터 1시간 간격으로 실행됩니다. 수동으로 `연결 해제`를 누르면 점검도 함께 중지되어 자동 재연결하지 않습니다.

VPN Gate는 자원봉사 공개 Relay입니다. 연결 성공은 서버 운영자를 신뢰한다는 의미가 아니며, 로그인·금융 등 민감한 용도에는 사용하지 않는 편이 안전합니다.
