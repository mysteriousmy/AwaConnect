//! Strict IGD subset. Discovery, device description and every control
//! request are pinned to the approved default gateway. Never follow DNS,
//! XML external entities, URL credentials or HTTP redirects.
use super::{Driver, LIFETIME, Lease, Router, Transport};
use crate::{http, model::id};
use anyhow::{Context, Result, bail, ensure};
use bytes::Bytes;
use http_body_util::Full;
use hyper::Request;
use quick_xml::{Reader, events::Event};
use std::{
    collections::BTreeMap,
    net::{Ipv4Addr, SocketAddr},
    time::Duration,
};
use tokio::{
    net::{TcpSocket, UdpSocket},
    time::timeout,
};
use url::{Host, Position, Url};

const SERVICES: [&str; 3] = [
    "urn:schemas-upnp-org:service:WANIPConnection:2",
    "urn:schemas-upnp-org:service:WANIPConnection:1",
    "urn:schemas-upnp-org:service:WANPPPConnection:1",
];
type Fields = BTreeMap<String, String>;
#[derive(Clone)]
pub struct Service {
    url: Url,
    kind: &'static str,
    label: String,
}
fn address(r: &Router, url: &Url) -> Result<SocketAddr> {
    ensure!(
        url.scheme() == "http"
            && url.host() == Some(Host::Ipv4(r.gateway))
            && url.username().is_empty()
            && url.password().is_none()
            && url.fragment().is_none()
            && url.as_str().len() < 2048,
        "invalid_gateway"
    );
    let port = url.port_or_known_default().context("invalid_gateway")?;
    ensure!(port == 80 || port >= 1024, "invalid_gateway");
    Ok((r.gateway, port).into())
}
fn fields(input: &[u8]) -> Result<(Fields, Vec<Fields>)> {
    let mut reader = Reader::from_reader(input);
    reader.config_mut().trim_text(true);
    let mut entries = Vec::new();
    let mut inside = None;
    let mut all = Fields::new();
    let mut depth = 0usize;
    let mut current = String::new();
    loop {
        match reader.read_event()? {
            Event::Start(tag) => {
                depth += 1;
                ensure!(depth <= 48, "invalid_gateway");
                current = std::str::from_utf8(tag.local_name().as_ref())?.to_owned();
                if current == "service" {
                    ensure!(inside.is_none(), "invalid_gateway");
                    inside = Some(Fields::new());
                }
            }
            Event::Text(data) => {
                if matches!(
                    current.as_str(),
                    "serviceType"
                        | "controlURL"
                        | "URLBase"
                        | "NewInternalClient"
                        | "NewInternalPort"
                        | "NewPortMappingDescription"
                        | "NewLeaseDuration"
                        | "NewExternalIPAddress"
                        | "NewReservedPort"
                        | "NewEnabled"
                        | "errorCode"
                ) {
                    let value = std::str::from_utf8(data.as_ref())?;
                    ensure!(
                        value.len() <= 2048 && !value.chars().any(char::is_control),
                        "invalid_gateway"
                    );
                    inside
                        .as_mut()
                        .unwrap_or(&mut all)
                        .insert(current.clone(), value.into());
                }
            }
            Event::End(tag) => {
                depth = depth.checked_sub(1).context("invalid_gateway")?;
                if tag.local_name().as_ref() == b"service" {
                    entries.push(inside.take().context("invalid_gateway")?);
                    ensure!(entries.len() <= 128, "invalid_gateway");
                }
                current.clear();
            }
            Event::DocType(_) => bail!("invalid_gateway"),
            Event::GeneralRef(_) if matches!(current.as_str(), "controlURL" | "URLBase") => {
                bail!("invalid_gateway")
            }
            Event::Eof => break,
            _ => {}
        }
    }
    ensure!(depth == 0 && inside.is_none(), "invalid_gateway");
    Ok((all, entries))
}
async fn request(
    r: &Router,
    url: &Url,
    soap: Option<(&str, &str, &str)>,
) -> Result<(Fields, Vec<Fields>)> {
    timeout(Duration::from_secs(2),async{
        let socket=TcpSocket::new_v4()?;
        socket.bind((r.local,0).into())?;
        let io=socket.connect(address(r,url)?).await?;
        let mut req=Request::builder().uri(&url[Position::BeforePath..]).header("Host",http::authority(url)).header("Connection","close");
        let data=if let Some((service,action,params))=soap{
            req=req.method("POST").header("Content-Type","text/xml; charset=\"utf-8\"")
                .header("SOAPAction",format!("\"{service}#{action}\""));
            format!(r#"<?xml version="1.0"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><u:{action} xmlns:u="{service}">{params}</u:{action}></s:Body></s:Envelope>"#)
        } else {String::new()};
        let res=http::call(io,req.body(Full::new(Bytes::from(data)))?).await?;
        let success=res.status().is_success();
        ensure!(success || (soap.is_some() && res.status().as_u16()==500),"invalid_gateway");
        let result=fields(&http::limited(res,128*1024).await?)?;
        ensure!(success || result.0.contains_key("errorCode"),"invalid_gateway");
        Ok(result)
    }).await?
}
async fn discover(r: &Router) -> Result<Url> {
    let socket = UdpSocket::bind((r.local, 0)).await?;
    let options = socket2::SockRef::from(&socket);
    options.set_multicast_ttl_v4(1)?;
    options.set_multicast_if_v4(&r.local)?;
    for st in [
        "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
        SERVICES[0],
    ] {
        let msg = format!(
            "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: {st}\r\n\r\n"
        );
        socket
            .send_to(msg.as_bytes(), (Ipv4Addr::new(239, 255, 255, 250), 1900))
            .await?;
    }
    timeout(Duration::from_millis(1800), async {
        let mut buf = [0u8; 4096];
        for _ in 0..64 {
            let (n, src) = socket.recv_from(&mut buf).await?;
            if src.ip() != r.gateway || n == buf.len() {
                continue;
            }
            let Ok(headers) = std::str::from_utf8(&buf[..n]) else {
                continue;
            };
            if !headers.starts_with("HTTP/1.1 200 ") {
                continue;
            }
            if let Some(url) = headers
                .lines()
                .filter_map(|l| l.split_once(':'))
                .find(|(name, _)| name.eq_ignore_ascii_case("location"))
                .and_then(|(_, v)| Url::parse(v.trim()).ok())
                .filter(|u| address(r, u).is_ok())
            {
                return Ok(url);
            }
        }
        bail!("gateway_unavailable")
    })
    .await?
}

impl Service {
    pub async fn probe(r: &Router) -> Result<Self> {
        let location = discover(r).await?;
        let (props, services) = request(r, &location, None).await?;
        let base = if let Some(url) = props.get("URLBase") {
            Url::parse(url)?
        } else {
            location
        };
        address(r, &base)?;
        for kind in SERVICES {
            if let Some(path) = services
                .iter()
                .find(|s| s.get("serviceType").is_some_and(|t| t == kind))
                .and_then(|s| s.get("controlURL"))
            {
                let url = base.join(path)?;
                address(r, &url)?;
                return Ok(Self {
                    url,
                    kind,
                    label: format!("Awa-{}", id(10)),
                });
            }
        }
        bail!("gateway_unavailable")
    }
    async fn call(&self, r: &Router, action: &str, params: &str) -> Result<Fields> {
        let (out, _) = request(r, &self.url, Some((self.kind, action, params))).await?;
        if let Some(code) = out.get("errorCode") {
            if action == "GetSpecificPortMappingEntry" && code == "714" {
                return Ok(out);
            }
            if code == "606" {
                bail!("gateway_denied")
            }
            bail!("gateway_unavailable")
        }
        Ok(out)
    }
    async fn owns(&self, r: &Router, params: &str, port: u16) -> Result<Option<u32>> {
        let data = self.call(r, "GetSpecificPortMappingEntry", params).await?;
        if data.contains_key("errorCode") {
            return Ok(None);
        }
        ensure!(
            data.get("NewInternalClient") == Some(&r.local.to_string())
                && data.get("NewInternalPort") == Some(&port.to_string())
                && data.get("NewPortMappingDescription") == Some(&self.label),
            "mapping_conflict"
        );
        Ok(Some(
            data.get("NewLeaseDuration")
                .context("invalid_gateway")?
                .parse()?,
        ))
    }
    pub async fn map(
        &self,
        r: &Router,
        kind: Transport,
        port: u16,
        old: Option<SocketAddr>,
        seconds: u32,
    ) -> Result<Lease> {
        let protocol = if kind == Transport::Udp { "UDP" } else { "TCP" };
        let prefix = |n| {
            format!(
                "<NewRemoteHost></NewRemoteHost><NewExternalPort>{n}</NewExternalPort><NewProtocol>{protocol}</NewProtocol>"
            )
        };
        let external = old.map_or(port, |a| a.port());
        let entry = prefix(external);
        if seconds == 0 {
            if self.owns(r, &entry, port).await?.is_some() {
                self.call(r, "DeletePortMapping", &entry).await?;
            }
            return Lease::new(
                Driver::Igd(self.clone()),
                kind,
                port,
                old.context("invalid_request")?,
                0,
                0,
            );
        }
        let info = self.call(r, "GetExternalIPAddress", "").await?;
        let ip = info
            .get("NewExternalIPAddress")
            .context("invalid_gateway")?
            .parse::<Ipv4Addr>()?;
        ensure!(super::lease_ip(kind, ip), "upstream_nat");
        let any = self.kind == SERVICES[0] && old.is_none();
        if !any {
            self.owns(r, &entry, port).await?;
        }
        let params = format!(
            "{entry}<NewInternalPort>{port}</NewInternalPort><NewInternalClient>{}</NewInternalClient><NewEnabled>1</NewEnabled><NewPortMappingDescription>{}</NewPortMappingDescription><NewLeaseDuration>{seconds}</NewLeaseDuration>",
            r.local, self.label
        );
        let action = if any {
            "AddAnyPortMapping"
        } else {
            "AddPortMapping"
        };
        let result = self.call(r, action, &params).await?;
        let assigned = if any {
            result
                .get("NewReservedPort")
                .context("invalid_gateway")?
                .parse()?
        } else {
            external
        };
        let lifetime = self
            .owns(r, &prefix(assigned), port)
            .await?
            .context("mapping_conflict")?;
        if !(30..=LIFETIME * 4).contains(&lifetime) || assigned < 1024 {
            let _ = self.call(r, "DeletePortMapping", &prefix(assigned)).await;
            bail!("invalid_gateway");
        }
        Lease::new(
            Driver::Igd(self.clone()),
            kind,
            port,
            (ip, assigned).into(),
            lifetime,
            seconds,
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn discovery_is_not_a_general_http_client() {
        let r = Router {
            gateway: Ipv4Addr::new(192, 168, 1, 1),
            local: Ipv4Addr::new(192, 168, 1, 10),
            token: String::new(),
        };
        for unsafe_url in [
            "http://192.168.1.2/a",
            "http://127.0.0.1/",
            "http://example.org/",
            "http://192.168.1.1:22/",
            "http://root@192.168.1.1/",
            "https://192.168.1.1/",
        ] {
            assert!(address(&r, &Url::parse(unsafe_url).unwrap()).is_err());
        }
        assert!(address(&r, &Url::parse("http://192.168.1.1:5000/desc.xml").unwrap()).is_ok());
        assert!(fields(br#"<!DOCTYPE root><root></root>"#).is_err());
    }
}
