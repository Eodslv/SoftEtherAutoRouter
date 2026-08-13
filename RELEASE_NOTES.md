# Beta release notes

> **개인용으로 GPT를 사용하여 만들었으며 다른 환경에서 작동하지 않을 수 있습니다.**

## Requirements

- Windows 10/11 x64
- SoftEther VPN Client installed
- Administrator privileges

## Important notice

The release executable is currently unsigned. Windows SmartScreen may display a warning. Verify the SHA-256 value shown on the GitHub Release page before running it.

VPN Gate servers are volunteer-operated public relays. Do not use them for sensitive sign-ins, financial transactions, or confidential data.

## Current limitations

- Encrypted DNS enforcement is not enabled yet.
- Whale WebRTC protection is still a status-warning feature.
- Domain split tunneling follows resolved host addresses and cannot automatically discover every CDN or subdomain.
- `melonbooks.co.jp` is the only HTTP/404 quality probe. Other configured domains are routing targets only.
