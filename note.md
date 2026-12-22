创建一个工作目录

cd workspace



开始环境准备:

安装mise以及准备dotnet SDK

mise use dotnet@11.0.101


添加avalonia项目模板:

dotnet new install Avalonia.Templates


在当前目录创建名为 AvaloniaSpi 的项目

dotnet new avalonia.mvvm -n AvaloniaSpi -m CommunityToolkit
